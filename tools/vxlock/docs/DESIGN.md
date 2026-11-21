# VxLock: VHDX 轻量级结构混淆锁与安全挂载设计方案

## 1. 项目概述与核心目标

### 1.1 需求背景
对于大容量（如 2TB）的 VHDX 虚拟硬盘文件，若使用全盘重新加密耗时漫长且开销巨大。本工具提供面向个人私密与防手滑场景的轻量级虚拟硬盘安全解决方案：
1. **秒级加锁/解锁**：只处理关键控制结构（默认前 8MB），耗时控制在数十毫秒以内。
2. **防现成工具提取**：彻底破坏 VHDX 容器头（`vhdxfile`、Header 1/2、Region Table）、重放日志、元数据表、BAT（块分配表）以及首块载荷数据（MBR、GPT 主分区表、NTFS 卷引导记录 VBR）。Windows 资源管理器、7-Zip、DiskGenius、R-Studio、PhotoRec 等工具均无法识别容器格式或解析出分区与目录树。
3. **命令行便捷挂载**：输入密码后直接解密并挂载为盘符；锁屏或闲置时自动卸载并恢复加锁状态。
4. **实施形态**：采用独立纯粹的方案 A（基于 .NET 8 构建 `VxLock.Core` 与 `VxLock.Cli`），后续可无缝作为模块挂载进 `HideFiles` GUI 的“工具”Tab。

### 1.2 绝对底线原则（Zero-Risk 原则）
- **绝不破坏原文件 1 字节真实数据**：即使遇到写入途中断电、死机、程序强杀、输入错误密码，必须保证 100% 可逆，绝不允许产生不可逆的损坏。
- **严格等长原地替换（0 字节长度变化）**：修改区域前后严格对齐，不改变物理文件整体大小，不产生任何后续数据块的偏移位移。
- **双向防断电保护**：不仅加锁时防止断电损坏，解锁还原过程中若发生断电，保留的 `.bin` 灾难备份包依然可以强制恢复。
- **空间容量溢出保护**：加锁前严格检验压缩加密后的包尺寸；若因极端高熵数据导致无法在预留空间内容纳，直接拒绝处理并报错，绝不越界写盘。

---

## 2. 核心架构与数据流

### 2.1 整体处理流程（压缩 -> 加密 -> 定长填充）

```mermaid
flowchart TD
    subgraph 加锁流程 [Lock Workflow]
        A["读取原文件前 N MB (默认 8MB)"] --> B["计算原始数据 SHA-256 哈希"]
        B --> C["快速压缩 (zlib Level 1)"]
        C --> D["校验压缩后体积: HeaderSize + CipherLen <= HeadSize?"]
        D -- "超出容量" --> D_ERR["报容量超限错误并安全中止，原文件未动"]
        D -- "校验通过" --> E["选定算法加密 (AES-256-GCM / ChaCha20-Poly1305)"]
        E --> F["生成 512 字节可扩展 LockedHeader + 密文包"]
        F --> G["【WAL 安全屏障】写入并强制落盘备份: target.vhdx.bin"]
        G --> H["用密码学随机噪点填充至严格 N MB 大小"]
        H --> I["原地覆盖写入 target.vhdx 前 N MB 并强制 fsync"]
    end

    subgraph 解锁流程 [Unlock Workflow]
        J["读取 target.vhdx 前 512 字节 LockedHeader (若损坏则读 .bin)"] --> K["校验 Magic (VHDXLOCK) 与协议版本"]
        K --> L["用户输入密码 -> 派生解密密钥"]
        L --> M["AEAD 认证解密 (验证 Tag)"]
        M -- "Tag 校验失败 (密码错误)" --> M_ERR["立即中断退出！严禁任何写盘操作！"]
        M -- "Tag 校验通过 (密码正确)" --> N["解压数据并校验原始 SHA-256"]
        N --> O["原地写回恢复原始 N MB 数据并强制 fsync"]
        O --> P["写入完全落盘后，清理或归档 .bin 临时备份"]
        P --> Q["(可选) 自动调用 virtdisk 原生 API 挂载虚拟磁盘"]
    end
```

---

## 3. 双向防断电与灾难恢复机制（WAL 两阶段提交）

在 2TB 文件上做原地写入，最大的风险是**写到一半断电或崩溃**。如果直接覆盖原文件，旧数据已被抹去一部分，新密文又不完整，会导致 2TB 磁盘永久损坏。

为此，VxLock 在加锁与解锁两个阶段均实施严格的 **Write-Ahead Logging (WAL)** 协议：

```mermaid
sequenceDiagram
    autonumber
    participant CLI as vxlock 引擎
    participant REC as target.vhdx.bin 备份文件
    participant VHDX as target.vhdx 原文件

    Note over CLI: 【加锁阶段防断电】
    CLI->>VHDX: 1. 独占读打开，读取前 N MB 并计算原始 SHA-256
    CLI->>CLI: 2. 内存压缩 + AEAD 加密生成恢复包 (RecPacket)
    CLI->>REC: 3. 写入 target.vhdx.bin.tmp 临时文件
    CLI->>REC: 4. 调用 Flush(true) / fsync 确保物理落盘
    CLI->>REC: 5. 原子重命名 target.vhdx.bin.tmp -> target.vhdx.bin
    Note over REC: ★ 此时恢复包已 100% 物理落地！之后任何断电均可通过 bin 备份自愈！
    CLI->>VHDX: 6. Seek(0) 原地覆盖写入定长密文包
    CLI->>VHDX: 7. 调用 Flush(true) / fsync 强制物理落盘

    Note over CLI: 【解锁阶段防断电】
    CLI->>VHDX: 8. 读取密文并验证密码，解压出原始 8MB 数据并比对 SHA-256
    Note over REC: ★ 解锁时绝不提前删除 .bin，确保原盘写入期间仍有备份！
    CLI->>VHDX: 9. Seek(0) 原地写回原始 8MB 数据
    CLI->>VHDX: 10. 调用 Flush(true) / fsync 强制落盘
    Note over VHDX: ★ 原盘已 100% 恢复为合法 VHDX！
    CLI->>REC: 11. 安全清理 target.vhdx.bin (或根据配置重命名为 .bak)
```

### 3.1 任意时点断电分析与自愈保证

| 断电发生阶段 | 原文件状态 | 恢复文件状态 | 自愈恢复策略 |
| :--- | :--- | :--- | :--- |
| **加锁：Phase 1** (读取与加密阶段) | 完好无损 | 不存在 | 无影响，下次重试即可 |
| **加锁：Phase 2** (写 `.bin.tmp` 阶段) | 完好无损 | 残留 `.tmp` 临时文件 | 无影响，下次启动自动清理 `.tmp` |
| **加锁：Phase 3** (写原文件途中断电) | **前 8MB 残损** | **完整有效** | 运行 `vxlock recover target.vhdx`，从 `.bin` 校验密码后完整写回，100% 复原 |
| **解锁：写原文件途中断电** | **前 8MB 残损** | **完整有效**（未删除） | 运行 `vxlock recover target.vhdx --rec target.vhdx.bin --force`，重新写回原数据 |
| **解锁完成落盘后断电** | 完好还原 | 待清理 | 原盘已经完整恢复，无需恢复 |

---

## 4. 二进制协议与数据结构设计（高扩展性 512 字节标准头）

为了保障未来的版本升级与功能扩展，自定义 LockedHeader 固定为 **512 字节**（对应标准磁盘 1 个物理扇区大小），预留充足的预留字段与扩展区。

### 4.1 LockedHeader 格式定义（固定 512 字节）

```
偏移 (Hex)   大小 (Bytes)   字段名              类型        说明
0x000..0x008   8             Magic               byte[8]     固定魔数：ASCII "VHDXLOCK"
0x008..0x00A   2             Version             uint16      协议版本号，当前为 1
0x00A..0x00C   2             HeaderSize          uint16      头部总尺寸，当前为 512
0x00C..0x00E   2             CipherAlgo          uint16      加密算法：1=AES-256-GCM, 2=ChaCha20-Poly1305
0x00E..0x010   2             CompressAlgo        uint16      压缩算法：1=zlib, 0=None
0x010..0x014   4             HeadSize            uint32      锁定区域总大小 (字节)，默认 8,388,608 (8MB)
0x014..0x018   4             CipherPayloadLen    uint32      密文载荷实际长度 (字节)
0x018..0x01C   4             OriginalDataLen     uint32      原始数据实际长度 (字节)，默认 8,388,608
0x01C..0x03C   32            Salt                byte[32]    PBKDF2/Argon2 随机盐值
0x03C..0x048   12            Nonce               byte[12]    AEAD 随机初始向量 Nonce
0x048..0x058   16            AuthTag             byte[16]    AEAD 认证标签 Tag (防误解密关键屏障)
0x058..0x078   32            OriginalSha256      byte[32]    原始解压缩后数据的 SHA-256 校验和
0x078..0x080   8             LockTimestampUtc    int64       加锁时间戳 (Unix Milliseconds UTC)
0x080..0x088   8             Flags               uint64      特性标志位 (位 0: 伴生 rec 备份已创建)
0x088..0x200   376           Reserved            byte[376]   保留扩展空间 (全 0 填充，供未来版本扩充)
```

### 4.2 锁定区物理布局（严格保持原长度，无膨胀）

```
文件偏移 0x000000 起始：
┌────────────────────────────────────────────────────────────────────────┐
│ [1] LockedHeader (固定 512 字节)                                        │
│     包含 Magic、版本、算法ID、HeadSize、密文长度、Salt、Nonce、Tag 等   │
├────────────────────────────────────────────────────────────────────────┤
│ [2] CipherPayload (实际大小约 20 KB ～ 120 KB)                         │
│     由指定算法加密的压缩包。                                           │
│     - 明文结构包含：zlib 压缩后的原始头部完整数据                      │
├────────────────────────────────────────────────────────────────────────┤
│ [3] Padding 伪随机填充区 (大小 = HeadSize - 512 - CipherPayloadLen)    │
│     用高质量加密伪随机数填满其余所有空间（通常约 8.2MB）               │
│     使整个头部对外呈现高熵的完全随机噪点状态，彻底掩盖任何数据结构     │
└────────────────────────────────────────────────────────────────────────┘
文件偏移 0x800000 (8MB) 之后：
┌────────────────────────────────────────────────────────────────────────┐
│ [4] 原 VHDX 后续载荷数据块 (完全不受影响，物理偏移毫厘不差)            │
└────────────────────────────────────────────────────────────────────────┘
```

---

## 5. 功能参数规范与选项

### 5.1 头部覆盖范围自定义（`--head`）
* **模式 1：8MB（默认推荐，`--head 8`）**
  * 覆盖范围：`0x000000 ～ 0x800000`。
  * 涵盖：File Identifier、Header 1/2、Region Table 1/2、Log Section、Metadata Region、BAT 块分配表，**以及第 0 块载荷（MBR 引导扇区、GPT 分区表、NTFS 卷引导记录 VBR）**。
  * 效果：外部取证工具即使以裸盘方式扫描，也找不到任何分区表。
* **模式 2：4MB（快速模式，`--head 4`）**
  * 覆盖范围：`0x000000 ～ 0x400000`。
  * 涵盖容器元数据与 BAT 块分配表，耗时更短（< 15ms）。
* **模式 3：自定义大小（`--head <MB>`）**
  * 支持任意合规的 MB 尺寸，程序自动在 Header 中记录，解密时自适应读取。

### 5.2 多加密算法支持（`--algo`）
* **`1` 或 `aes-gcm`（默认推荐）**：标准 AES-256-GCM，具有广泛的 CPU 硬件指令集加速（AES-NI），在 x64 平台吞吐极高，耗时 < 0.1ms。
* **`2` 或 `chacha20`**：标准 ChaCha20-Poly1305，高软件性能、天然抗侧信道攻击。.NET 8 原生支持。

### 5.3 独立备份恢复文件（`.bin`）
* 加锁成功后，默认在目标文件同级目录下保留 `xxx.vhdx.bin`。
* 该文件仅包含 `LockedHeader + CipherPayload`，体积仅约几十 KB。
* 即使原 VHDX 头部被恶意改写或断电写烂，只要 `.bin` 文件在，配合密码即可通过 `vxlock recover` 满血还原（同时兼容旧版 `.rec` 命名）。

---

## 6. Windows 原生虚拟磁盘挂载与联动

### 6.1 零依赖 Native 挂载引擎
不依赖系统是否安装 Hyper-V，直接通过 Windows 内核级虚拟磁盘驱动接口（`virtdisk.dll` P/Invoke）：
* **挂载核心 API**：`OpenVirtualDisk` -> `AttachVirtualDisk`
* **卸载核心 API**：`OpenVirtualDisk` -> `DetachVirtualDisk`
* **自动盘符获取**：挂载后调用 `GetVirtualDiskPhysicalPath` 配合 `SetupDi` 检索分配的盘符。

### 6.2 锁屏自动安全卸载设计（`vxlock-guard.ps1`）
为防止用户锁屏离开电脑时明文暴露，编写配套守护脚本：
* 监听 Windows 事件 `Win32_ProcessStartTrace` 或 `Microsoft.Win32.SystemEvents.SessionSwitch`。
* 捕获工作站锁屏（`SessionLock`）事件后，立即调用 `vxlock unmount` 安全分离虚拟磁盘并就地加锁。
