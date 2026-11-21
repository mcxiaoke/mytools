# VxLock: VHDX 轻量级结构混淆锁与安全挂载工具 (v2.0)

专为大容量（GB ～ 2TB+）VHDX 虚拟硬盘设计的高性能、零风险结构混淆锁与安全挂载联动工具。基于 .NET 8 与 Windows 原生内核 API 构建。

---

## 核心特性

- ⚡ **毫秒级极速处理**：原地混淆/还原 VHDX 核心结构。在 5400 RPM 机械硬盘上实测锁定耗时约 300~400 ms，在 NVMe SSD 上 < 50 ms。
- 🎯 **策略 D：三锚点精准定向混淆 (Tri-Anchor Obfuscation, 默认开启)**：
  - **锚点 1（Head，默认 24MB）**：彻底吞没 VHDX 容器头、BAT 映射表、GPT 分区表、16MB MSR 分区、**20MB 处的 NTFS 主卷引导记录 VBR 及 `$MFTMirr`**。
  - **锚点 2（$MFT，主文件表，默认 2MB）**：定向狙杀统领全部分区文件与目录索引的 `$MFT`（例如 696.67 MB 处），覆写为高熵 CSPRNG 伪随机数，**彻底抹杀 `FILE` 记录签名与全部目录树及文件名**。
  - **锚点 3（Backup VBR，卷尾扇区）**：抹除卷尾备份卷引导扇区。
  - **取证对抗效果**：常规取证软件（DMDE、R-Studio、Autopsy、DiskGenius）无法挂载分区，全盘扫描也无法拼凑目录树或提取文件名。
- 🛡️ **绝对底线 Zero-Risk 保护**：
  - **严格等长原地写**：处理前后物理文件长度毫厘不差，不产生任何数据块偏移位移。
  - **WAL 两阶段提交防断电**：加锁与解锁全流程采用两阶段提交安全屏障（`.bin.tmp` $\to$ `fsync` $\to$ `.bin` $\to$ 原位改写）。伴生 `.bin` 文件保存所有锚点的全量加密备份，即使多锚点写入途中遭遇突发断电拔线，亦可通过伴生 `.bin` 恢复包一键 100% 满血复原。
  - **密码错误即刻拦截**：基于 AEAD（认证加密）标签校验，输错密码在 0.01ms 内报错阻断，绝不触碰任何写盘操作。
  - **容量超限熔断保护**：严格校验压缩加密后体积，一旦极端高熵数据超出头部空间直接报错中止，原盘毫发无损。
- 🔒 **多算法支持与高扩展性**：
  - 支持 **AES-256-GCM**（CPU 硬件指令集加速）与 **ChaCha20-Poly1305**（内置 Windows 10 兼容的 RFC 8439 引擎）。
  - 采用标准 512 字节定长 `LockedHeader` (v2)，具备版本控制、锚点计数与充足的未来扩展保留区。
- 🔌 **原生挂载与锁屏联动**：
  - 基于 Windows `virtdisk.dll` P/Invoke 原生驱动，**零依赖 Hyper-V**，全版本 Windows 10/11 开箱即用。
  - 配套 `vxlock-guard.ps1` 监听 Windows 工作站锁屏事件（`Win + L`），检测到锁屏后自动优雅分离虚拟磁盘并就地加锁。

---

## 项目结构 (`VxLock.slnx`)

```
tools/vxlock/
├── VxLock.slnx                     # 现代化 .NET 解决方案配置
├── docs/
│   ├── DESIGN.md                   # 架构与底层协议设计规范 (v2.0)
│   ├── VHDX_NTFS_METADATA_ANALYSIS.md # 2TB VHDX 元数据分布与取证攻防实证
│   └── CHANGES-20261121.md         # 详细开发与测试变更日志
├── src/
│   ├── VxLock.Core/                # 核心引擎类库 (.NET 8)
│   │   ├── Model/                  # 数据模型、512B LockedHeader、AnchorBundle
│   │   ├── Analysis/               # NtfsLayoutDetector (GPT/MBR/BPB/$MFT 自动探测)
│   │   ├── Crypto/                 # AES-GCM / ChaCha20-Poly1305 / PBKDF2
│   │   ├── Compression/            # Zlib 极速无损压缩
│   │   ├── Engine/                 # VhdxLockEngine 与 RecoveryEngine (WAL 多锚点)
│   │   └── Native/                 # virtdisk.dll 原生挂载驱动接口
│   └── VxLock.Cli/                 # 独立命令行程序
├── scripts/
│   └── vxlock-guard.ps1            # 锁屏自动安全守护脚本 (Stage 2)
├── tests/
│   └── VxLock.Tests/               # xUnit 自动化单元与集成测试 (6 个用例全通)
└── dist/
    └── vxlock.exe                  # 独立免安装可执行程序
```

---

## 常用命令与示例

### 1. 混淆锁定 VHDX（默认三锚点模式）
```powershell
# 默认启用三锚点模式（头部 24MB + $MFT 2MB + Backup VBR）
vxlock lock E:\Temp\mydata.vhdx --pin "MyPassword123"

# 指定算法 (1=aes-gcm, 2=chacha20) 或降级为仅混淆头部的单区模式
vxlock lock E:\Temp\mydata.vhdx --pin "MyPassword123" --single-anchor --head 8
```

### 2. 还原解锁 VHDX
```powershell
# 自动识别三锚点模式并逐个原位还原全部结构
vxlock unlock E:\Temp\mydata.vhdx --pin "MyPassword123"
```

### 3. 一键解锁并挂载
```powershell
# 若处于锁定状态，会自动提示或使用 --pin 先解锁，随后直接挂载为 Windows 盘符（需要管理员权限）
vxlock mount E:\Temp\mydata.vhdx --pin "MyPassword123"
```

### 4. 卸载分离（可选自动重新加锁）
```powershell
# 单纯安全分离卸载
vxlock unmount E:\Temp\mydata.vhdx

# 卸载后立即就地混淆锁定
vxlock unmount E:\Temp\mydata.vhdx --relock --pin "MyPassword123"
```

### 5. 灾难自愈（断电或意外损坏恢复）
```powershell
# 当原文件头部异常或断电损毁时，通过伴生 .bin 恢复包一键满血自愈所有锚点
vxlock recover E:\Temp\mydata.vhdx --pin "MyPassword123"
```

### 6. 查看状态与元数据
```powershell
vxlock status E:\Temp\mydata.vhdx
```

### 7. 锁屏自动安全守护
```powershell
# 启动后台监听，检测到锁屏 (Win+L) 时自动分离并锁死虚拟硬盘
.\scripts\vxlock-guard.ps1 -VhdxPath "E:\Temp\mydata.vhdx" -Pin "MyPassword123" -AutoMountOnStart
```
