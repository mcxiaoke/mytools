# VxLock: VHDX 轻量级结构混淆锁与安全挂载工具

专为大容量（GB ～ 2TB+）VHDX 虚拟硬盘设计的高性能、零风险结构混淆锁与安全挂载联动工具。基于 .NET 8 与 Windows 原生内核 API 构建。

---

## 核心特性

- ⚡ **毫秒级极速处理**：原地混淆/还原 VHDX 前 8MB 核心结构（容器头、BAT 映射表、MBR/GPT 分区表、NTFS 卷引导记录），处理 2TB 虚拟磁盘耗时仅需数十毫秒。
- 🛡️ **绝对底线 Zero-Risk 保护**：
  - **严格等长原地写**：处理前后物理文件长度毫厘不差，不产生任何数据块偏移位移。
  - **WAL 两阶段提交防断电**：加锁与解锁全流程采用两阶段提交安全屏障（`.bin.tmp` $\to$ `fsync` $\to$ `.bin` $\to$ 原位改写），即便写入中途突遇断电拔线，亦可通过伴生 `.bin` 恢复包一键 100% 满血复原。
  - **密码错误即刻拦截**：基于 AEAD（认证加密）标签校验，输错密码在 0.01ms 内报错阻断，绝不触碰任何写盘操作。
  - **容量超限熔断保护**：严格校验压缩加密后体积，一旦极端高熵数据超出头部空间直接报错中止，原盘毫发无损。
- 🔒 **多算法支持与高扩展性**：
  - 支持 **AES-256-GCM**（CPU 硬件指令集加速）与 **ChaCha20-Poly1305**（内置 Windows 10 兼容的 RFC 8439 引擎）。
  - 采用标准 512 字节定长 `LockedHeader`，具备版本控制、校验哈希与充足的未来扩展保留区。
- 🔌 **原生挂载与锁屏联动**：
  - 基于 Windows `virtdisk.dll` P/Invoke 原生驱动，**零依赖 Hyper-V**，全版本 Windows 10/11 开箱即用。
  - 配套 `vxlock-guard.ps1` 监听 Windows 工作站锁屏事件（`Win + L`），检测到锁屏后自动优雅分离虚拟磁盘并就地加锁。

---

## 项目结构 (`VxLock.slnx`)

```
tools/vxlock/
├── VxLock.slnx                     # 现代化 .NET 解决方案配置
├── docs/
│   ├── DESIGN.md                   # 架构与底层协议设计规范
│   └── CHANGES-20261121.md         # 详细开发与测试变更日志
├── src/
│   ├── VxLock.Core/                # 核心引擎类库 (.NET 8)
│   │   ├── Model/                  # 数据模型与 512B LockedHeader
│   │   ├── Crypto/                 # AES-GCM / ChaCha20-Poly1305 / PBKDF2
│   │   ├── Compression/            # Zlib 极速无损压缩
│   │   ├── Engine/                 # VhdxLockEngine 与 RecoveryEngine (WAL)
│   │   └── Native/                 # virtdisk.dll 原生挂载驱动接口
│   └── VxLock.Cli/                 # 独立命令行程序
├── scripts/
│   └── vxlock-guard.ps1            # 锁屏自动安全守护脚本 (Stage 2)
├── tests/
│   └── VxLock.Tests/               # xUnit 自动化单元与集成测试
└── dist/
    └── vxlock.exe                  # 独立免安装可执行程序
```

---

## 常用命令与示例

### 1. 混淆锁定 VHDX
```powershell
# 默认锁定前 8MB（覆盖容器头、BAT映射表与 GPT/NTFS 首扇区）
vxlock lock E:\Temp\mydata.vhdx --pin "MyPassword123"

# 指定算法 (1=aes-gcm, 2=chacha20) 或指定 4MB 快速模式
vxlock lock E:\Temp\mydata.vhdx --pin "MyPassword123" --head 4 --algo 2
```

### 2. 还原解锁 VHDX
```powershell
vxlock unlock E:\Temp\mydata.vhdx --pin "MyPassword123"
```

### 3. 一键解锁并挂载
```powershell
# 若处于锁定状态，会自动提示或使用 --pin 先解锁，随后直接挂载为 Windows 盘符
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
# 当原文件头部异常或断电损毁时，通过伴生 .bin 恢复包一键还原
vxlock recover E:\Temp\mydata.vhdx --rec E:\Temp\mydata.vhdx.bin --pin "MyPassword123"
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
