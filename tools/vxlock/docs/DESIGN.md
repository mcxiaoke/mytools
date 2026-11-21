# VxLock: VHDX 轻量级结构混淆锁与安全挂载设计方案 (v2.0)

## 1. 项目概述与核心目标

### 1.1 需求背景
对于大容量（如 2TB）的 VHDX 虚拟硬盘文件，若使用全盘重新加密耗时漫长且开销巨大。本工具提供面向个人私密与防手滑场景的轻量级虚拟硬盘安全解决方案：
1. **毫秒级加锁/解锁**：只处理关键控制结构与核心元数据锚点，加锁耗时控制在数十毫秒至数百毫秒以内（即使在 5400RPM 机械硬盘上亦在 0.4 秒以内，NVMe SSD 上在 50ms 以内）。
2. **防现成工具与专业取证软件提取（策略 D：三锚点定向混淆）**：
   - **锚点 1（Head，默认 24MB）**：彻底破坏 VHDX 容器头（`vhdxfile`、Header 1/2、Region Table）、重放日志、元数据表、BAT（块分配表）以及首块载荷数据（MBR、GPT 主分区表、16MB MSR 分区、**20MB 处的 NTFS 主卷引导记录 VBR 及 `$MFTMirr`**）。
   - **锚点 2（$MFT，主文件表，默认 2MB）**：定向狙杀卷内部统领所有文件与目录索引的 `$MFT`（通常在数百 MB 处，如样本中的 696.67 MB 处），覆写为高熵 CSPRNG 伪随机数，**彻底抹除 `FILE` 魔数与整棵目录树及所有文件名**。
   - **锚点 3（Backup VBR，备份卷引导扇区，512B）**：抹除卷尾最后一个扇区的备份引导记录。
   - 攻防效果：外部取证工具（如 DMDE、R-Studio、Autopsy、DiskGenius）无法挂载分区，全盘扫描也无法拼凑目录树或提取文件名。
3. **命令行便捷挂载**：输入密码后直接解密并挂载为盘符；锁屏或闲置时自动卸载并恢复加锁状态。
4. **实施形态**：采用独立纯粹的方案 A（基于 .NET 8 构建 `VxLock.Core` 与 `VxLock.Cli`），后续可无缝作为模块挂载进 `HideFiles` GUI 的“工具”Tab。

### 1.2 绝对底线原则（Zero-Risk 原则）
- **绝不破坏原文件 1 字节真实数据**：即使遇到写入途中断电、死机、程序强杀、输入错误密码，必须保证 100% 可逆，绝不允许产生不可逆的损坏。
- **严格等长原地替换（0 字节长度变化）**：修改区域前后严格对齐，不改变物理文件整体大小，不产生任何后续数据块的偏移位移。
- **双向防断电保护**：不仅加锁时防止断电损坏，解锁还原过程中若发生断电，保留的 `.bin` 灾难备份包依然可以强制恢复。
- **空间容量溢出保护**：加锁前严格检验压缩加密后的包尺寸；若因极端高熵数据导致无法在预留空间内容纳，直接拒绝处理并报错，绝不越界写盘。

---

## 2. 核心架构与多锚点数据流

### 2.1 策略 D：三锚点精准定向混淆模型 (Tri-Anchor Obfuscation)

```mermaid
flowchart TD
    subgraph 虚拟磁盘物理分布
        H1["物理 0 ~ 24 MB<br>【锚点 1: 容器与引导区】<br>VHDX头 + BAT + GPT + MSR + 主VBR (20MB)"]
        H2["物理 696.67 MB<br>【锚点 2: 目录索引核心】<br>$MFT 主文件表 (前 2MB, Record 0~2048)"]
        H3["物理 2050.00 MB<br>【锚点 3: 卷尾备份区】<br>Backup VBR (512 字节)"]
    end

    subgraph 加锁阶段 [Lock Pipeline]
        P1["读取 3 个锚点原始数据"] --> P2["AnchorBundle 打包 (带 XLKP 签名)"]
        P2 --> P3["计算全局 SHA-256 指纹"]
        P3 --> P4["Zlib 压缩 (仅约 435 KB)"]
        P4 --> P5["AES-256-GCM / ChaCha20 AEAD 加密"]
        P5 --> P6["生成 512B LockedHeader (v2)"]
        P6 --> P7["【WAL 阶段 1】原子写入伴生 target.vhdx.bin 并落盘"]
        P7 --> P8["【WAL 阶段 2】原地混淆写入原文件:"]
        P8 --> W1["- 头部写 LockedHeader + 密文 + CSPRNG 随机填充"]
        P8 --> W2["- $MFT 位置覆写 2MB CSPRNG 随机噪声 (抹除 FILE 签名)"]
        P8 --> W3["- 卷尾写入 512B 随机噪声 (抹除备份引导区)"]
        W1 & W2 & W3 --> P9["调用 Flush(true) 强制物理盘片落盘"]
    end

    subgraph 解锁阶段 [Unlock Pipeline]
        U1["读取原文件 LockedHeader (或从 .bin 读取)"] --> U2["用户输入 PIN 派生解密密钥"]
        U2 --> U3["AEAD 认证解密 (验证 AuthTag，密码错误立即退出)"]
        U3 --> U4["Zlib 解压并校验全局 SHA-256 指纹"]
        U4 --> U5["AnchorBundle 解包出所有锚点原始字节与物理偏移"]
        U5 --> U6["逐个锚点原位写回原文件相应物理偏移处"]
        U6 --> U7["调用 Flush(true) 强制物理落盘"]
        U7 --> U8["安全清理伴生 .bin 文件"]
    end
```

---

## 3. 双向防断电与灾难恢复机制（WAL 两阶段提交）

在 2TB 文件上做原地写入，最大的风险是**写到一半断电或崩溃**。如果直接覆盖原文件，旧数据已被抹去一部分，新密文又不完整，会导致 2TB 磁盘永久损坏。

为此，VxLock 在加锁与解锁两个阶段均实施严格的 **Write-Ahead Logging (WAL)** 协议，且伴生恢复文件（`.bin`）全量持久化**所有锚点（Head + $MFT + Backup VBR）**的加密副本：

```mermaid
sequenceDiagram
    autonumber
    participant CLI as vxlock 引擎
    participant REC as target.vhdx.bin 伴生备份
    participant VHDX as target.vhdx 原文件

    Note over CLI: 【加锁阶段防断电】
    CLI->>VHDX: 1. 独占打开，读取 Head 24MB、探测读取 $MFT 2MB 与 Backup VBR 512B
    CLI->>CLI: 2. 打包为 AnchorBundle，Zlib 压缩 + AEAD 加密生成恢复载荷
    CLI->>REC: 3. 写入 target.vhdx.bin.tmp 临时文件
    CLI->>REC: 4. 调用 Flush(true) / fsync 确保伴生包物理落盘
    CLI->>REC: 5. 原子重命名 target.vhdx.bin.tmp -> target.vhdx.bin
    Note over REC: ★ 此时所有锚点的原始数据已 100% 物理落地！之后任何断电均可通过 bin 自愈！
    CLI->>VHDX: 6. Seek(0) 原地写入 LockedHeader + 密文 + 随机噪声
    CLI->>VHDX: 7. Seek(MftOffset) 写入 2MB 随机噪声抹除 FILE 魔数
    CLI->>VHDX: 8. Seek(VbrOffset) 写入 512B 随机噪声抹除备份引导区
    CLI->>VHDX: 9. 调用 Flush(true) / fsync 强制物理落盘

    Note over CLI: 【解锁阶段防断电】
    CLI->>VHDX: 10. 读取密文并验证密码，解密解压出全部锚点数据并比对全局 SHA-256
    Note over REC: ★ 解锁写盘时绝不提前删除 .bin，确保原盘写入期间仍有完备备份！
    CLI->>VHDX: 11. 逐一原位写回 Head 24MB、$MFT 2MB、Backup VBR 512B
    CLI->>VHDX: 12. 调用 Flush(true) / fsync 强制落盘
    Note over VHDX: ★ 原盘所有结构已 100% 恢复！
    CLI->>REC: 13. 安全清理 target.vhdx.bin (或根据配置归档)
```

### 3.1 任意时点断电分析与自愈保证

| 断电发生阶段 | 原文件状态 | 伴生恢复文件状态 | 自愈恢复策略 |
| :--- | :--- | :--- | :--- |
| **加锁：Phase 1** (读取与加密阶段) | 完好无损 | 不存在 | 无影响，下次重试即可 |
| **加锁：Phase 2** (写 `.bin.tmp` 阶段) | 完好无损 | 残留 `.tmp` 临时文件 | 无影响，下次启动自动清理 `.tmp` |
| **加锁：Phase 3** (写原文件多锚点途中断电) | **部分锚点残损/不一致** | **完整有效** | 运行 `vxlock recover target.vhdx`，从 `.bin` 校验密码后逐一精准写回所有锚点，100% 复原 |
| **解锁：写原文件途中断电** | **部分锚点残损** | **完整有效**（未删除） | 运行 `vxlock recover target.vhdx --pin <pin>`，重新自愈写回原数据 |
| **解锁完成落盘后断电** | 完好还原 | 待清理 | 原盘已经完整恢复，无需恢复 |

---

## 4. 二进制协议与数据结构设计

### 4.1 LockedHeader 格式定义（固定 512 字节，协议版本 2）

```
偏移 (Hex)   大小 (Bytes)   字段名              类型        说明
0x000..0x008   8             Magic               byte[8]     固定魔数：ASCII "VHDXLOCK"
0x008..0x00A   2             Version             uint16      协议版本号，当前为 2 (支持三锚点)
0x00A..0x00C   2             HeaderSize          uint16      头部总尺寸，固定 512 字节
0x00C..0x00E   2             CipherAlgo          uint16      加密算法：1=AES-256-GCM, 2=ChaCha20-Poly1305
0x00E..0x010   2             CompressAlgo        uint16      压缩算法：1=zlib, 0=None
0x010..0x014   4             HeadSize            uint32      头部锁定范围 (字节)，默认 25,165,824 (24MB)
0x014..0x018   4             CipherPayloadLen    uint32      密文载荷实际长度 (字节)
0x018..0x01C   4             OriginalDataLen     uint32      原始未压缩明文包总长度 (字节)
0x01C..0x03C   32            Salt                byte[32]    PBKDF2 随机盐值
0x03C..0x048   12            Nonce               byte[12]    AEAD 随机初始向量 Nonce
0x048..0x058   16            AuthTag             byte[16]    AEAD 认证标签 Tag (防误解密关键屏障)
0x058..0x078   32            OriginalSha256      byte[32]    原始明文包解压后的 SHA-256 校验和
0x078..0x080   8             LockTimestampUtc    int64       加锁时间戳 (Unix Milliseconds UTC)
0x080..0x088   8             Flags               uint64      特性标志位 (位 0: 保留rec, 位 1: TriAnchorMode)
0x088..0x08A   2             AnchorCount         uint16      锚点数量 (例如 3: Head, Mft, BackupVbr)
0x08A..0x200   374           Reserved            byte[374]   保留扩展空间 (全 0 填充，供未来版本扩充)
```

### 4.2 AnchorBundle 锚点打包协议（明文载荷结构）

解压后的原始明文采用结构化打包格式存储：

```
+-----------------------------------------------------------+
| BundleMagic (4 字节): 0x584C4B50 ("XLKP" 小端序)          |
| AnchorCount (2 字节, uint16)                              |
| Reserved    (2 字节, uint16)                              |
+-----------------------------------------------------------+
| [Anchor 0: Head]                                          |
|   Type (1 字节): 0 (Head)                                 |
|   Reserved (3 字节)                                       |
|   PhysicalOffset (8 字节, int64): 0x00000000              |
|   Length (4 字节, int32): 25,165,824 (24 MB)              |
|   Data: 24MB 原始头部二进制                               |
+-----------------------------------------------------------+
| [Anchor 1: $MFT]                                          |
|   Type (1 字节): 1 (Mft)                                  |
|   Reserved (3 字节)                                       |
|   PhysicalOffset (8 字节, int64): 0x2B8AA000 (696.67 MB)   |
|   Length (4 字节, int32): 2,097,152 (2 MB)                |
|   Data: 2MB 原始主文件表二进制                            |
+-----------------------------------------------------------+
| [Anchor 2: Backup VBR]                                    |
|   Type (1 字节): 2 (BackupVbr)                            |
|   Reserved (3 字节)                                       |
|   PhysicalOffset (8 字节, int64): 0x801FFE00 (2050.00 MB)  |
|   Length (4 字节, int32): 512                             |
|   Data: 512 字节原始备份引导扇区                          |
+-----------------------------------------------------------+
```

---

## 5. 寻址与探测算法规范

`NtfsLayoutDetector` 具备自适应解析能力：
1. **GPT 模式探测**：定位物理 4MB 处（`payloadBaseOffset`）的 LBA 1（GPT Header），解析 LBA 2 起始的 Partition Entries，匹配 Basic Data GUID (`ebd0a0a2-b9e5-4433-87c0-68b6b72699c7`)，提取 `StartingLBA` 与 `EndingLBA`。
2. **MBR 模式探测**：定位 LBA 0 处的分区项，检索类型为 `0x07` 的 NTFS 分区。
3. **BPB 解析**：在分区起始处读取 VBR，校验 `NTFS    ` 签名，提取 `BytesPerSector`（通常 512）、`SectorsPerCluster`（通常 8）、`MftStartLcn`（主文件表起始簇号）。
4. **有效性核验**：
   $$\text{MftPhysicalOffset} = \text{PartOffset} + (\text{MftStartLcn} \times \text{ClusterSize})$$
   读取该偏移处前 4 字节，必须匹配 `FILE` 魔数；若匹配成功，将其纳入第二锚点，否则安全降级为单区模式。

---

## 6. 功能参数规范与选项

### 6.1 混淆模式与选项
* **`--tri-anchor`（默认开启）**：策略 D 三锚点定向混淆模式（Head 24MB + $MFT 2MB + Backup VBR 512B）。
* **`--single-anchor` 或 `--no-deep`**：降级为仅混淆头部单一连续区（单锚点模式）。
* **`--head <MB>`**：自定义头部混淆范围（单位 MB，默认 24MB，覆盖引导、GPT、MSR 与主 VBR）。
* **`--mft-size <MB>`**：自定义 $MFT 混淆大小（默认 2MB，覆盖 2048 个 MFT Records）。
* **`--algo <1|2>`**：指定加密算法：1=aes-gcm (默认硬件加速), 2=chacha20。
* **`--no-rec`**：加锁时不保留伴生 `.bin` 备份文件。
* **`--rec <path>`**：指定自定义 `.bin` 备份文件路径。
