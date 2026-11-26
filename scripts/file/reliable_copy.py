#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
高可靠大文件断点续传复制工具 (针对 TB 级超大文件性能与可靠性优化)
适用于 VHDX、磁盘镜像、AI 大模型权重等超大文件
支持：
- 三段异步流水线 (4MB 切片流式读/增量MD5/写并发，固定低内存占用)
- Windows 顺序扫描优化 (FILE_FLAG_SEQUENTIAL_SCAN) 与连续空间预分配 (FileAllocationInfo)
- 轻量级常量大小元数据 (仅记录最近分块与采样锚点，断点续传时实读源文件末尾分块校验并支持自动回退)
- 间隔 / 随机抽查校验 (--verify / --random / --samples)
"""

import sys
import os
import time
import json
import queue
import random
import shutil
import hashlib
import ctypes
import argparse
import threading

if sys.platform == "win32":
    import msvcrt
    from ctypes import wintypes

# ==================== 配置 ====================
DEFAULT_CHUNK_SIZE = 32 * 1024 * 1024   # 默认 32MB 逻辑分块（兼顾 T 级文件元数据精度与断点粒度）
IO_BLOCK_SIZE = 4 * 1024 * 1024         # 底层流式 I/O 切片大小 4MB
PIPELINE_SLOTS = 12                     # 预分配槽位数 (12 * 4MB = 48MB 固定内存)
DEFAULT_SYNC_INTERVAL = 0               # 默认中途不强制 os.fsync（0 表示仅结束/中断时落盘）
META_SAVE_INTERVAL = 512 * 1024 * 1024  # 每 512MB 落盘一次轻量元数据
RECENT_TAIL_CHUNKS = 8                  # 元数据仅保留最新 8 个已写分块哈希
RESUME_VERIFY_CHUNKS = 4                # 断点续传时实读对比源文件末尾最多 4 个分块
DEFAULT_VERIFY_SAMPLES = 100            # 抽查校验默认采样块数
MAX_RETRIES = 5                         # 遇临时 I/O 错误时最大重试次数
RETRY_DELAY = 2.0                       # 重试间隔基准秒数

ES_CONTINUOUS = 0x80000000
ES_SYSTEM_REQUIRED = 0x00000001


def set_thread_execution_state(prevent_sleep: bool):
    """阻止 Windows 在拷贝期间自动进入睡眠"""
    if sys.platform == "win32":
        try:
            flag = (ES_CONTINUOUS | ES_SYSTEM_REQUIRED) if prevent_sleep else ES_CONTINUOUS
            ctypes.windll.kernel32.SetThreadExecutionState(flag)
        except Exception:
            pass


def format_bytes(size: float) -> str:
    for unit in ['B', 'KB', 'MB', 'GB', 'TB']:
        if size < 1024.0:
            return f"{size:.2f} {unit}"
        size /= 1024.0
    return f"{size:.2f} PB"


def format_time(seconds: float) -> str:
    if seconds < 0 or seconds > 3600 * 24 * 30:
        return "计算中..."
    m, s = divmod(int(seconds), 60)
    h, m = divmod(m, 60)
    if h > 0:
        return f"{h}小时{m}分{s}秒"
    elif m > 0:
        return f"{m}分{s}秒"
    return f"{s}秒"


def parse_size(value: str) -> int:
    """解析带单位的容量字符串（如 32M、64MB、2G、0），单位按 1024 进制计算。"""
    s = value.strip().upper()
    if s in ("0", "0B"):
        return 0
    units = [
        ("TB", 1024 ** 4), ("T", 1024 ** 4),
        ("GB", 1024 ** 3), ("G", 1024 ** 3),
        ("MB", 1024 ** 2), ("M", 1024 ** 2),
        ("KB", 1024), ("K", 1024),
        ("B", 1),
    ]
    for suffix, mult in units:
        if s.endswith(suffix):
            num = float(s[:-len(suffix)].strip())
            if num < 0:
                raise ValueError(f"大小不能为负数: {value}")
            return int(num * mult)
    num = int(s)
    if num < 0:
        raise ValueError(f"大小不能为负数: {value}")
    return num


def open_sequential_win32(path: str, write: bool = False, resume: bool = False, prealloc_size: int = 0):
    """
    在 Windows 上使用 FILE_FLAG_SEQUENTIAL_SCAN 打开文件，并在新建/扩展写时通过
    FileAllocationInfo 预分配连续物理空间（不改变逻辑 EOF）。非 Windows 回退普通 open。
    """
    if sys.platform != "win32":
        mode = ("r+b" if resume else "wb") if write else "rb"
        return open(path, mode)

    GENERIC_READ = 0x80000000
    GENERIC_WRITE = 0x40000000
    FILE_SHARE_READ = 0x00000001
    CREATE_ALWAYS = 2
    OPEN_EXISTING = 3
    FILE_ATTRIBUTE_NORMAL = 0x00000080
    FILE_FLAG_SEQUENTIAL_SCAN = 0x08000000
    FILE_ALLOCATION_INFO_CLASS = 5
    INVALID_HANDLE = wintypes.HANDLE(-1).value

    class FILE_ALLOCATION_INFO(ctypes.Structure):
        _fields_ = [("AllocationSize", ctypes.c_int64)]

    k32 = ctypes.windll.kernel32
    k32.CreateFileW.restype = wintypes.HANDLE
    k32.CreateFileW.argtypes = [
        wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
        ctypes.c_void_p, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE
    ]
    k32.SetFileInformationByHandle.restype = wintypes.BOOL
    k32.SetFileInformationByHandle.argtypes = [
        wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD
    ]

    if write:
        access = GENERIC_READ | GENERIC_WRITE
        disp = OPEN_EXISTING if resume else CREATE_ALWAYS
        flags = FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN
        os_flags = os.O_RDWR | os.O_BINARY
        py_mode = "r+b"
    else:
        access = GENERIC_READ
        disp = OPEN_EXISTING
        flags = FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN
        os_flags = os.O_RDONLY | os.O_BINARY
        py_mode = "rb"

    handle = k32.CreateFileW(path, access, FILE_SHARE_READ, None, disp, flags, None)
    if handle == INVALID_HANDLE or handle is None:
        # 无法用 CreateFileW 打开时回退标准 open
        mode = ("r+b" if resume else "wb") if write else "rb"
        return open(path, mode)

    if write and prealloc_size > 0:
        try:
            info = FILE_ALLOCATION_INFO(prealloc_size)
            k32.SetFileInformationByHandle(
                handle, FILE_ALLOCATION_INFO_CLASS, ctypes.byref(info), ctypes.sizeof(info)
            )
        except Exception:
            pass

    try:
        fd = msvcrt.open_osfhandle(handle, os_flags)
    except Exception:
        k32.CloseHandle(handle)
        mode = ("r+b" if resume else "wb") if write else "rb"
        return open(path, mode)

    return os.fdopen(fd, py_mode, closefd=True)


def read_exact_into(f_src, buf: bytearray, to_read: int) -> int:
    """使用预分配缓冲区读取指定字节数，直到读满或遇到 EOF。"""
    view = memoryview(buf)[:to_read]
    total = 0
    while total < to_read:
        n = f_src.readinto(view[total:])
        if not n:
            break
        total += n
    return total


def compute_chunk_md5(f, offset: int, length: int, buf: bytearray) -> str:
    """在指定偏移位置读取单个逻辑分块（支持流式复用小缓冲）并计算 MD5。"""
    f.seek(offset)
    ctx = hashlib.md5()
    remaining = length
    buf_cap = len(buf)
    while remaining > 0:
        step = min(buf_cap, remaining)
        got = read_exact_into(f, buf, step)
        if got != step:
            raise EOFError(f"读取偏移 {offset} 处分块失败: 预期 {step} 字节，实际 {got} 字节")
        ctx.update(memoryview(buf)[:got])
        remaining -= got
    return ctx.hexdigest()


class MetaManager:
    """管理轻量级 *.copy_meta.json 元数据（恒定 < 10KB，仅存最近分块与均匀抽检锚点）"""
    def __init__(self, meta_path: str, src_path: str, dst_path: str, src_size: int, src_mtime: float, chunk_size: int):
        self.meta_path = meta_path
        self.src_path = src_path
        self.dst_path = dst_path
        self.src_size = src_size
        self.src_mtime = src_mtime
        self.chunk_size = chunk_size
        self.loaded_from_disk = False
        self.data = self._load_or_init()

    def _load_or_init(self):
        if os.path.exists(self.meta_path):
            try:
                with open(self.meta_path, "r", encoding="utf-8") as f:
                    d = json.load(f)
                if d.get("src_size") == self.src_size and abs(d.get("src_mtime", 0) - self.src_mtime) < 1.0:
                    existing_chunk_size = d.get("chunk_size")
                    if isinstance(existing_chunk_size, int) and existing_chunk_size > 0:
                        if existing_chunk_size != self.chunk_size and d.get("status") != "COMPLETED":
                            print(
                                f"ℹ️ 检测到未完成任务的元数据分块大小为 {format_bytes(existing_chunk_size)}，"
                                f"沿用该分块大小以继续断点续传。"
                            )
                        self.chunk_size = existing_chunk_size
                    self.loaded_from_disk = True
                    return d
                else:
                    print("⚠️ 检测到元数据与当前源文件指纹不符（源文件可能已被修改）。")
            except Exception as e:
                print(f"⚠️ 读取元数据文件失败 ({e})，重新初始化。")

        total_chunks = (self.src_size + self.chunk_size - 1) // self.chunk_size if self.src_size > 0 else 0
        return {
            "version": "2.0",
            "status": "IN_PROGRESS",
            "src_path": self.src_path,
            "dst_path": self.dst_path,
            "src_size": self.src_size,
            "src_mtime": self.src_mtime,
            "chunk_size": self.chunk_size,
            "total_chunks": total_chunks,
            "completed_bytes": 0,
            "completed_chunks": 0,
            "recent_chunks": [],
            "sample_chunks": [],
            "start_time": time.strftime("%Y-%m-%d %H:%M:%S"),
            "last_update": time.strftime("%Y-%m-%d %H:%M:%S"),
        }

    def record_chunk(self, chunk_idx: int, chunk_hash: str, sample_indices: set):
        recent = self.data.setdefault("recent_chunks", [])
        recent.append({"index": chunk_idx, "md5": chunk_hash})
        if len(recent) > RECENT_TAIL_CHUNKS:
            del recent[:-RECENT_TAIL_CHUNKS]

        if chunk_idx in sample_indices:
            samples = self.data.setdefault("sample_chunks", [])
            if not samples or samples[-1]["index"] != chunk_idx:
                samples.append({"index": chunk_idx, "md5": chunk_hash})

    def save(self):
        self.data["last_update"] = time.strftime("%Y-%m-%d %H:%M:%S")
        tmp_path = self.meta_path + ".tmp"
        try:
            with open(tmp_path, "w", encoding="utf-8") as f:
                json.dump(self.data, f, indent=2, ensure_ascii=False)
            if os.path.exists(self.meta_path):
                os.replace(tmp_path, self.meta_path)
            else:
                os.rename(tmp_path, self.meta_path)
        except Exception as e:
            print(f"\n⚠️ 保存元数据失败: {e}")

    def mark_completed(self):
        self.data["status"] = "COMPLETED"
        self.data["end_time"] = time.strftime("%Y-%m-%d %H:%M:%S")
        self.save()


def _build_sample_index_set(total_chunks: int, max_samples: int = DEFAULT_VERIFY_SAMPLES) -> set:
    if total_chunks <= 0:
        return set()
    if total_chunks <= max_samples:
        return set(range(total_chunks))
    return {round(i * (total_chunks - 1) / (max_samples - 1)) for i in range(max_samples)}


def _select_verify_indices(total_chunks: int, samples: int, random_mode: bool) -> list:
    if total_chunks <= 0:
        return []
    k = min(max(1, samples), total_chunks)
    if k >= total_chunks:
        return list(range(total_chunks))
    if k == 1:
        return [0]
    if random_mode:
        # 首尾必检，其余在中间区间随机抽取不重复块
        middle_pool = range(1, total_chunks - 1)
        chosen = random.sample(middle_pool, k - 2) if k > 2 else []
        return sorted([0, *chosen, total_chunks - 1])
    return sorted({round(i * (total_chunks - 1) / (k - 1)) for i in range(k)})


def _resolve_resume_point(src: str, dst: str, src_size: int, chunk_size: int, meta: MetaManager):
    """
    结合目标文件当前大小与源文件末尾分块实读对比，确定安全断点：
    - 若目标文件存在且比源文件小（或有未完成元数据），实读对比断点前最近数个分块及首块 #0；
    - 若末尾块因断电未完全落盘而失配，自动向前回退最多 RESUME_VERIFY_CHUNKS 块定位一致点；
    - 若首块或回退区间全部失配，则安全回退到 0 字节重传。
    """
    if not os.path.exists(dst):
        return 0

    dst_size = os.path.getsize(dst)
    if dst_size <= 0:
        return 0

    aligned_dst_chunks = min(dst_size, src_size) // chunk_size
    if meta.loaded_from_disk:
        candidate_chunks = aligned_dst_chunks
    else:
        # 元数据丢失时，仅当目标小于源文件才尝试基于实读哈希自动衔接断点
        if dst_size >= src_size:
            return 0
        candidate_chunks = aligned_dst_chunks

    if candidate_chunks <= 0:
        return 0

    buf = bytearray(min(IO_BLOCK_SIZE, chunk_size))
    recent_map = {
        entry["index"]: entry["md5"]
        for entry in meta.data.get("recent_chunks", [])
        if isinstance(entry, dict) and "index" in entry and "md5" in entry
    }

    print(f"🔍 正在与源文件实时比对断点前分块哈希 (候选已写: {candidate_chunks} 块)...")
    try:
        with open_sequential_win32(src, write=False) as f_src, open(dst, "rb") as f_dst:
            # 首先验证首块 #0 是否一致，防止误续传同名无关文件
            first_len = min(chunk_size, src_size)
            src_h0 = compute_chunk_md5(f_src, 0, first_len, buf)
            dst_h0 = compute_chunk_md5(f_dst, 0, first_len, buf)
            if src_h0 != dst_h0:
                print("⚠️ 目标文件首块 #0 与源文件不一致，无法续传，将重新覆盖复制。")
                return 0

            # 从候选末尾向前回溯核验最近 RESUME_VERIFY_CHUNKS 块
            lower_bound = max(0, candidate_chunks - RESUME_VERIFY_CHUNKS)
            verified_end_chunk = 0
            consecutive_ok = 0

            for idx in range(candidate_chunks - 1, lower_bound - 1, -1):
                offset = idx * chunk_size
                length = min(chunk_size, src_size - offset)
                dst_h = compute_chunk_md5(f_dst, offset, length, buf)
                src_h = compute_chunk_md5(f_src, offset, length, buf)

                meta_h = recent_map.get(idx)
                if dst_h == src_h and (meta_h is None or dst_h == meta_h):
                    if verified_end_chunk == 0:
                        verified_end_chunk = idx + 1
                    consecutive_ok += 1
                    # 找到安全一致尾部后，最多再往回确认 1 块即可
                    if consecutive_ok >= 2 or idx == 0:
                        break
                else:
                    print(f"⚠️ 第 #{idx} 块实测校验不一致（可能因意外中断未落盘），自动向前回退...")
                    verified_end_chunk = 0
                    consecutive_ok = 0

            if verified_end_chunk <= 0:
                print("⚠️ 断点附近分块均未通过校验，将从头重新复制。")
                return 0

            if verified_end_chunk < candidate_chunks:
                print(f"↩️ 已安全回退至第 {verified_end_chunk} 块 ({format_bytes(verified_end_chunk * chunk_size)})。")

            return verified_end_chunk * chunk_size
    except Exception as e:
        print(f"⚠️ 断点比对过程出错 ({e})，将从头重新复制。")
        return 0


def verify_file(
    target_path: str,
    src_override: str = None,
    samples: int = DEFAULT_VERIFY_SAMPLES,
    random_mode: bool = False,
):
    """
    抽查校验目标文件完整性（默认等间隔抽查，可选 --random 随机抽查）：
    - 若源文件存在（显式传入或元数据中记录且尺寸一致），直接双边对比源文件与目标文件分块 MD5；
    - 若源文件不可访问，则回退校验元数据中保存的采样锚点与末尾块哈希。
    """
    meta = None
    meta_path = target_path if target_path.endswith(".copy_meta.json") else target_path + ".copy_meta.json"
    if os.path.exists(meta_path):
        try:
            with open(meta_path, "r", encoding="utf-8") as f:
                meta = json.load(f)
        except Exception as e:
            print(f"⚠️ 读取元数据文件失败 ({e})，尝试直接双边对比。")

    dst_path = target_path if not target_path.endswith(".copy_meta.json") else (meta.get("dst_path") if meta else None)
    if not dst_path or not os.path.exists(dst_path):
        print(f"❌ 目标文件不存在: {dst_path}")
        return False

    src_path = src_override or (meta.get("src_path") if meta else None)
    has_src = bool(src_path and os.path.isfile(src_path))

    try:
        dst_size = os.path.getsize(dst_path)
    except OSError as e:
        print(f"❌ 获取目标文件大小失败: {e}")
        return False

    if has_src:
        src_size = os.path.getsize(src_path)
        if dst_size != src_size:
            print(f"❌ 文件大小不一致！目标文件: {format_bytes(dst_size)}, 源文件: {format_bytes(src_size)}")
            return False
        if src_size == 0:
            print("✅ 空文件 (0 B) 校验通过！")
            return True

        chunk_size = (meta.get("chunk_size") if meta else None) or DEFAULT_CHUNK_SIZE
        total_chunks = (src_size + chunk_size - 1) // chunk_size
        check_indices = _select_verify_indices(total_chunks, samples, random_mode)
        mode_desc = f"{'随机' if random_mode else '间隔'}双边对比抽查 (抽取 {len(check_indices)} 块，涵盖首尾)"
        sample_bytes = sum(min(chunk_size, src_size - idx * chunk_size) for idx in check_indices)

        print("=" * 65)
        print(f"🔎 启动目标文件双边抽查校验: {dst_path}")
        print(f" • 对比源文件: {src_path}")
        print(f" • 校验模式: {mode_desc}")
        print(f" • 文件总大小: {format_bytes(src_size)} (共 {total_chunks} 块，块大小 {format_bytes(chunk_size)})")
        print(f" • 待检数据量: {format_bytes(sample_bytes)}")
        print("=" * 65)

        buf = bytearray(min(IO_BLOCK_SIZE, chunk_size))
        start_t = time.time()
        with open(src_path, "rb") as f_src, open(dst_path, "rb") as f_dst:
            for seq, idx in enumerate(check_indices):
                offset = idx * chunk_size
                to_read = min(chunk_size, src_size - offset)
                try:
                    src_hash = compute_chunk_md5(f_src, offset, to_read, buf)
                    dst_hash = compute_chunk_md5(f_dst, offset, to_read, buf)
                except EOFError as e:
                    print(f"\n❌ 第 #{idx} 块读取失败: {e}")
                    return False

                if dst_hash != src_hash:
                    print(f"\n❌ 第 #{idx} 块双边校验失败！")
                    print(f"   - 物理偏移量: {format_bytes(offset)}")
                    print(f"   - 源文件 MD5: {src_hash}")
                    print(f"   - 目标文件 MD5: {dst_hash}")
                    return False

                pct = (seq + 1) / len(check_indices) * 100.0
                sys.stdout.write(f"\r校验进度: {pct:6.2f}% ({seq + 1}/{len(check_indices)} 块) [检验块 #{idx}]")
                sys.stdout.flush()

        duration = time.time() - start_t
        speed = (sample_bytes * 2 / duration) / (1024 * 1024) if duration > 0 else 0
        print(f"\n\n✅ [{mode_desc}] 100% 通过！所有抽检块与源文件完全一致。")
        print(f" • 耗时: {duration:.2f} 秒 | 双边总读取速度: {speed:.1f} MB/s")
        print("=" * 65)
        return True

    # 无源文件可访问时，回退校验元数据中保存的采样锚点与末尾块
    if not meta:
        print(f"❌ 未找到源文件且缺失元数据文件: {meta_path}")
        return False

    src_size = meta.get("src_size", 0)
    if dst_size != src_size:
        print(f"❌ 文件大小不一致！目标文件: {format_bytes(dst_size)}, 元数据记录: {format_bytes(src_size)}")
        return False
    if src_size == 0:
        print("✅ 空文件 (0 B) 校验通过！")
        return True

    chunk_size = meta.get("chunk_size", DEFAULT_CHUNK_SIZE)
    anchors = {}
    for item in meta.get("sample_chunks", []) + meta.get("recent_chunks", []):
        if isinstance(item, dict) and "index" in item and "md5" in item:
            anchors[item["index"]] = item["md5"]

    if not anchors:
        print("❌ 元数据中没有记录任何可校验的分块哈希！")
        return False

    check_indices = sorted(anchors.keys())
    if random_mode and len(check_indices) > samples:
        check_indices = sorted(random.sample(check_indices, samples))
    elif len(check_indices) > samples:
        step_indices = _select_verify_indices(len(check_indices), samples, False)
        check_indices = [check_indices[i] for i in step_indices]

    sample_bytes = sum(min(chunk_size, src_size - idx * chunk_size) for idx in check_indices)
    mode_desc = f"离线元数据锚点{'随机' if random_mode else '间隔'}抽查 (共 {len(check_indices)} 块)"

    print("=" * 65)
    print(f"🔎 启动目标文件离线锚点校验: {dst_path}")
    print(f" • 校验模式: {mode_desc}")
    print(f" • 待检数据量: {format_bytes(sample_bytes)}")
    print("=" * 65)

    buf = bytearray(min(IO_BLOCK_SIZE, chunk_size))
    start_t = time.time()
    with open(dst_path, "rb") as f_dst:
        for seq, idx in enumerate(check_indices):
            offset = idx * chunk_size
            to_read = min(chunk_size, src_size - offset)
            try:
                actual_hash = compute_chunk_md5(f_dst, offset, to_read, buf)
            except EOFError as e:
                print(f"\n❌ 第 #{idx} 块读取失败: {e}")
                return False

            expected_hash = anchors[idx]
            if actual_hash != expected_hash:
                print(f"\n❌ 第 #{idx} 块哈希校验失败！")
                print(f"   - 物理偏移量: {format_bytes(offset)}")
                print(f"   - 实际读取 MD5: {actual_hash}")
                print(f"   - 元数据预期 MD5: {expected_hash}")
                return False

            pct = (seq + 1) / len(check_indices) * 100.0
            sys.stdout.write(f"\r校验进度: {pct:6.2f}% ({seq + 1}/{len(check_indices)} 块) [检验块 #{idx}]")
            sys.stdout.flush()

    duration = time.time() - start_t
    speed = (sample_bytes / duration) / (1024 * 1024) if duration > 0 else 0
    print(f"\n\n✅ [{mode_desc}] 100% 通过！所有锚点哈希匹配。")
    print(f" • 耗时: {duration:.2f} 秒 | 校验读取速度: {speed:.1f} MB/s")
    print("=" * 65)
    return True


def _queue_put_cancellable(q: queue.Queue, item, stop_event: threading.Event) -> bool:
    while not stop_event.is_set():
        try:
            q.put(item, timeout=0.1)
            return True
        except queue.Full:
            continue
    return False


def _queue_get_cancellable(q: queue.Queue, stop_event: threading.Event):
    while not stop_event.is_set():
        try:
            return True, q.get(timeout=0.1)
        except queue.Empty:
            continue
    return False, None


def copy_with_metadata(
    src: str,
    dst: str,
    interrupt_after_chunks: int = 0,
    chunk_size: int = DEFAULT_CHUNK_SIZE,
    sync_interval: int = DEFAULT_SYNC_INTERVAL,
):
    src = os.path.abspath(src)
    dst = os.path.abspath(dst)
    meta_path = dst + ".copy_meta.json"

    if chunk_size <= 0:
        print(f"❌ 分块大小必须大于 0: {chunk_size}")
        return False

    if not os.path.isfile(src):
        print(f"❌ 源文件不存在: {src}")
        return False

    src_stat = os.stat(src)
    src_size = src_stat.st_size
    src_mtime = src_stat.st_mtime

    dst_dir = os.path.dirname(dst)
    if dst_dir and not os.path.exists(dst_dir):
        os.makedirs(dst_dir, exist_ok=True)

    meta = MetaManager(meta_path, src, dst, src_size, src_mtime, chunk_size)
    chunk_size = meta.chunk_size

    # 如果元数据记录已完成且目标尺寸匹配
    if meta.data.get("status") == "COMPLETED" and os.path.exists(dst) and os.path.getsize(dst) == src_size:
        print("=" * 65)
        print("🎉 元数据表明该文件此前已完整复制成功 (COMPLETED)！")
        print(f" • 完成时间: {meta.data.get('end_time')}")
        print(f" • 逻辑分块总数: {meta.data.get('total_chunks')} 块 (每块 {format_bytes(chunk_size)})")
        print(f" • 元数据路径: {meta_path}")
        print(" • 提示: 可使用 --verify 参数快速抽查该文件的完整性。")
        print("=" * 65)
        return True

    # 空文件直接处理
    if src_size == 0:
        with open(dst, "wb"):
            pass
        meta.data["completed_bytes"] = 0
        meta.data["completed_chunks"] = 0
        meta.mark_completed()
        print("🎉 [成功] 空文件已创建并完成元数据记录。")
        return True

    # 结合实读源文件末尾分块确定安全断点
    resume_bytes = _resolve_resume_point(src, dst, src_size, chunk_size, meta)
    valid_chunk_count = resume_bytes // chunk_size

    if resume_bytes > 0:
        meta.data["completed_bytes"] = resume_bytes
        meta.data["completed_chunks"] = valid_chunk_count
        meta.data["recent_chunks"] = [
            c for c in meta.data.get("recent_chunks", []) if c.get("index", -1) < valid_chunk_count
        ]
        meta.data["sample_chunks"] = [
            c for c in meta.data.get("sample_chunks", []) if c.get("index", -1) < valid_chunk_count
        ]
        print(f" • 断点确认: 从第 {valid_chunk_count} 块 ({format_bytes(resume_bytes)}) 继续传输！")
    else:
        meta.data["completed_bytes"] = 0
        meta.data["completed_chunks"] = 0
        meta.data["recent_chunks"] = []
        meta.data["sample_chunks"] = []

    # 磁盘空间预检
    needed_bytes = src_size - resume_bytes
    try:
        free_space = shutil.disk_usage(dst_dir).free
        if free_space < needed_bytes + 1024 * 1024 * 1024:
            print(f"❌ 目标磁盘空间不足！剩余 {format_bytes(free_space)}，还需 {format_bytes(needed_bytes)}")
            return False
    except Exception:
        pass

    io_block = min(IO_BLOCK_SIZE, chunk_size)
    num_buffers = PIPELINE_SLOTS
    total_chunks = (src_size + chunk_size - 1) // chunk_size
    sample_indices = _build_sample_index_set(total_chunks, DEFAULT_VERIFY_SAMPLES)

    set_thread_execution_state(True)
    is_resume = os.path.exists(dst) and resume_bytes > 0

    bytes_copied = resume_bytes
    completed_chunk_bytes = resume_bytes
    completed_chunks = valid_chunk_count
    session_copied = 0
    session_chunks = 0
    since_last_sync = 0
    since_last_meta = 0

    start_time = time.time()
    last_ui_update = start_time
    last_speed_time = start_time
    last_speed_bytes = 0
    current_speed = 0.0

    print("=" * 65)
    print(f"🚀 开始传输数据 (轻量元数据: {os.path.basename(meta_path)})")
    print(
        f" • 逻辑分块: {format_bytes(chunk_size)} | I/O切片: {format_bytes(io_block)} x {num_buffers} 槽位 "
        f"| 中途fsync: {'每 ' + format_bytes(sync_interval) if sync_interval > 0 else '关闭'}"
    )
    print("=" * 65)

    free_q: queue.Queue = queue.Queue(maxsize=num_buffers)
    hash_q: queue.Queue = queue.Queue(maxsize=num_buffers)
    write_q: queue.Queue = queue.Queue(maxsize=num_buffers)
    for _ in range(num_buffers):
        free_q.put(bytearray(io_block))

    stop_event = threading.Event()
    worker_error = {"msg": None}

    def set_error(msg: str):
        if worker_error["msg"] is None:
            worker_error["msg"] = msg
        stop_event.set()

    def reader_worker(f_src):
        pos = resume_bytes
        try:
            while pos < src_size and not stop_event.is_set():
                ok, buf = _queue_get_cancellable(free_q, stop_event)
                if not ok:
                    return

                chunk_idx = pos // chunk_size
                chunk_end = min(src_size, (chunk_idx + 1) * chunk_size)
                to_read = min(io_block, chunk_end - pos)
                is_chunk_last = (pos + to_read == chunk_end)

                read_len = 0
                for attempt in range(1, MAX_RETRIES + 1):
                    try:
                        read_len = read_exact_into(f_src, buf, to_read)
                        break
                    except (IOError, OSError) as e:
                        print(f"\n⚠️ 读错误: {e}，第 {attempt} 次重试...")
                        if attempt == MAX_RETRIES:
                            set_error(f"读取源文件在多次重试后仍失败: {e}")
                            return
                        if stop_event.wait(RETRY_DELAY * attempt):
                            return
                        f_src.seek(pos)

                if read_len != to_read:
                    set_error("遇到异常 EOF，源文件大小可能缩减。")
                    return

                pos += read_len
                if not _queue_put_cancellable(hash_q, (chunk_idx, is_chunk_last, buf, read_len), stop_event):
                    return

            _queue_put_cancellable(hash_q, None, stop_event)
        except Exception as e:
            set_error(f"读线程异常: {e}")

    def hasher_worker():
        ctx = hashlib.md5()
        try:
            while not stop_event.is_set():
                ok, item = _queue_get_cancellable(hash_q, stop_event)
                if not ok:
                    return
                if item is None:
                    _queue_put_cancellable(write_q, None, stop_event)
                    return

                chunk_idx, is_chunk_last, buf, read_len = item
                ctx.update(memoryview(buf)[:read_len])
                chunk_hash = None
                if is_chunk_last:
                    chunk_hash = ctx.hexdigest()
                    ctx = hashlib.md5()

                if not _queue_put_cancellable(write_q, (chunk_idx, chunk_hash, buf, read_len), stop_event):
                    return
        except Exception as e:
            set_error(f"校验线程异常: {e}")

    f_src = None
    f_dst = None
    t_reader = None
    t_hasher = None

    try:
        f_src = open_sequential_win32(src, write=False)
        f_dst = open_sequential_win32(dst, write=True, resume=is_resume, prealloc_size=src_size)
        if resume_bytes > 0:
            f_dst.seek(resume_bytes)
            f_dst.truncate(resume_bytes)
            f_src.seek(resume_bytes)

        t_reader = threading.Thread(target=reader_worker, args=(f_src,), daemon=True)
        t_hasher = threading.Thread(target=hasher_worker, daemon=True)
        t_reader.start()
        t_hasher.start()

        while True:
            if interrupt_after_chunks > 0 and session_chunks >= interrupt_after_chunks:
                print(f"\n⚠️ [模拟测试] 已达到设定的测试中断块数 ({interrupt_after_chunks} 块)，触发主动中断！")
                raise KeyboardInterrupt()

            ok, item = _queue_get_cancellable(write_q, stop_event)
            if not ok:
                if worker_error["msg"]:
                    print(f"\n❌ {worker_error['msg']}")
                return False

            if item is None:
                break

            chunk_idx, chunk_hash, buf, slice_len = item
            view = memoryview(buf)[:slice_len]

            write_ok = False
            for attempt in range(1, MAX_RETRIES + 1):
                try:
                    f_dst.write(view)
                    write_ok = True
                    break
                except (IOError, OSError) as e:
                    print(f"\n⚠️ 写错误: {e}，第 {attempt} 次重试...")
                    if attempt == MAX_RETRIES:
                        print(f"\n❌ 写入目标文件在多次重试后仍失败: {e}")
                        stop_event.set()
                        return False
                    time.sleep(RETRY_DELAY * attempt)
                    f_dst.seek(bytes_copied)

            view.release()
            _queue_put_cancellable(free_q, buf, stop_event)

            if not write_ok:
                return False

            bytes_copied += slice_len
            session_copied += slice_len
            since_last_sync += slice_len
            since_last_meta += slice_len

            if chunk_hash is not None:
                meta.record_chunk(chunk_idx, chunk_hash, sample_indices)
                completed_chunk_bytes = bytes_copied
                completed_chunks += 1
                session_chunks += 1

            # 可选周期物理刷盘
            if sync_interval > 0 and since_last_sync >= sync_interval:
                f_dst.flush()
                os.fsync(f_dst.fileno())
                since_last_sync = 0

            # 轻量级元数据定期保存（仅数 KB）
            if (since_last_meta >= META_SAVE_INTERVAL and chunk_hash is not None) or bytes_copied >= src_size:
                since_last_meta = 0
                meta.data["completed_bytes"] = completed_chunk_bytes
                meta.data["completed_chunks"] = completed_chunks
                meta.save()

            # 刷新进度条
            now = time.time()
            if now - last_ui_update >= 0.5 or bytes_copied == src_size:
                dt = now - last_speed_time
                if dt >= 1.0:
                    current_speed = (session_copied - last_speed_bytes) / dt
                    last_speed_bytes = session_copied
                    last_speed_time = now

                percent = (bytes_copied / src_size) * 100.0
                bar_len = 25
                filled = int(bar_len * bytes_copied // src_size)
                bar = "█" * filled + "░" * (bar_len - filled)
                remaining = src_size - bytes_copied
                eta = (remaining / current_speed) if current_speed > 1024 else 0

                sys.stdout.write(
                    f"\r[{bar}] {percent:6.2f}% | "
                    f"{format_bytes(bytes_copied)} / {format_bytes(src_size)} | "
                    f"{format_bytes(current_speed)}/s | "
                    f"剩余: {format_time(eta):<10}"
                )
                sys.stdout.flush()
                last_ui_update = now

        # 传输完成：最终统一物理刷盘一次确保落盘安全
        f_dst.flush()
        os.fsync(f_dst.fileno())

        meta.data["completed_bytes"] = bytes_copied
        meta.data["completed_chunks"] = completed_chunks
        meta.mark_completed()
        total_elapsed = time.time() - start_time
        avg_speed = (session_copied / total_elapsed) if total_elapsed > 0 else 0
        print("\n\n" + "=" * 65)
        print("🎉 [成功] 文件已 100% 写入完毕并物理落盘！")
        print(f" • 本次耗时: {total_elapsed:.2f} 秒 | 平均速度: {format_bytes(avg_speed)}/s")
        print(f"📄 轻量元数据: {meta_path}")
        print(f"🔒 状态已置为: COMPLETED (总分块 {completed_chunks} 块，已记录最近 {len(meta.data.get('recent_chunks', []))} 块与 {len(meta.data.get('sample_chunks', []))} 个抽检锚点)")
        print("💡 提示: 可执行 python reliable_copy.py --verify <目标路径> 进行间隔或随机抽查。")
        print("=" * 65)
        return True

    except KeyboardInterrupt:
        stop_event.set()
        print("\n\n🛑 [中断处理] 捕获到中断信号。")
        print("💾 正在固化已写入内容与安全断点元数据...")
        try:
            if f_dst is not None:
                f_dst.flush()
                os.fsync(f_dst.fileno())
        except Exception:
            pass
        meta.data["completed_bytes"] = completed_chunk_bytes
        meta.data["completed_chunks"] = completed_chunks
        meta.save()
        print(f"📌 断点已安全保存至: {meta_path}")
        print(f"💡 已确认完整分块: {format_bytes(completed_chunk_bytes)} ({completed_chunk_bytes / src_size * 100:.2f}%)")
        return False
    finally:
        stop_event.set()
        if t_reader is not None:
            t_reader.join(timeout=5.0)
        if t_hasher is not None:
            t_hasher.join(timeout=5.0)
        if f_src is not None:
            try:
                f_src.close()
            except Exception:
                pass
        if f_dst is not None:
            try:
                f_dst.close()
            except Exception:
                pass
        set_thread_execution_state(False)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="高可靠 TB 级超大文件断点续传复制工具")
    parser.add_argument("source", nargs="?", help="源文件路径 (校验模式下可传目标文件、元数据文件，或同时传 <源文件> <目标文件>)")
    parser.add_argument("destination", nargs="?", help="目标文件路径")
    parser.add_argument("--verify", action="store_true", help="执行抽查校验 (默认等间隔均匀抽查，涵盖首尾)")
    parser.add_argument("--random", action="store_true", help="配合 --verify 使用随机抽查模式 (默认间隔抽查)")
    parser.add_argument(
        "--samples", "--max-sample-chunks", dest="samples", type=int, default=DEFAULT_VERIFY_SAMPLES,
        help=f"抽查校验采样的分块数量 (默认 {DEFAULT_VERIFY_SAMPLES})"
    )
    parser.add_argument("--chunk-size", default="32M", help="逻辑分块大小，支持 K/M/G 后缀 (默认 32M)")
    parser.add_argument("--sync-interval", default="0", help="中途物理 fsync 间隔，0 表示仅结束/中断时落盘 (默认 0)")
    parser.add_argument("--test-interrupt", type=int, default=0, help="测试用：在拷贝指定逻辑块数后主动中断")

    args = parser.parse_args()

    if args.verify:
        if args.source and args.destination:
            src_override = args.source
            target_p = args.destination
        else:
            src_override = None
            target_p = args.destination or args.source
            if not target_p:
                target_p = input("请输入要校验的目标文件或元数据路径: ").strip().strip('"').strip("'")

        success = verify_file(
            target_p,
            src_override=src_override,
            samples=args.samples,
            random_mode=args.random,
        )
        sys.exit(0 if success else 1)

    src_p = args.source or input("请输入【源文件路径】: ").strip().strip('"').strip("'")
    dst_p = args.destination or input("请输入【目标文件路径】: ").strip().strip('"').strip("'")

    if not src_p or not dst_p:
        print("路径不能为空！")
        sys.exit(1)

    try:
        chunk_bytes = parse_size(args.chunk_size)
        sync_bytes = parse_size(args.sync_interval)
    except ValueError as e:
        print(f"❌ 参数解析失败: {e}")
        sys.exit(1)

    ok = copy_with_metadata(
        src_p,
        dst_p,
        interrupt_after_chunks=args.test_interrupt,
        chunk_size=chunk_bytes,
        sync_interval=sync_bytes,
    )
    sys.exit(0 if ok else 1)
