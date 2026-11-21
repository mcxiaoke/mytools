using System.Security.Principal;
using System.Text;
using VxLock.Core;
using VxLock.Core.Engine;
using VxLock.Core.Model;
using VxLock.Core.Native;

namespace VxLock.Cli;

public static class Program
{
    private static readonly VhdxLockEngine LockEngine = new();
    private static readonly RecoveryEngine RecoveryEngine = new();

    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        if (args.Length > 0 && args[0] is "-v" or "--version" or "version")
        {
            Console.WriteLine(BuildInfo.FullVersionString);
            return 0;
        }

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return 0;
        }

        string command = args[0].ToLowerInvariant();
        string? targetPath = null;
        string? pin = null;
        uint headMb = 24; // 默认升级为 24MB (覆盖 VHDX + GPT + MSR + NTFS VBR)
        bool enableTriAnchor = true; // 默认启用策略 D 三锚点模式
        int mftSizeMb = 2; // 默认混淆 2MB $MFT
        CipherAlgorithm cipherAlgo = CipherAlgorithm.Aes256Gcm;
        bool keepRec = true;
        string? customRecPath = null;
        bool force = false;
        bool readOnly = false;
        bool relock = false;

        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("--pin", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                pin = args[++i];
            }
            else if (a.Equals("--head", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (uint.TryParse(args[++i], out uint parsed))
                    headMb = parsed;
            }
            else if (a.Equals("--single-anchor", StringComparison.OrdinalIgnoreCase) || a.Equals("--no-deep", StringComparison.OrdinalIgnoreCase))
            {
                enableTriAnchor = false;
            }
            else if (a.Equals("--tri-anchor", StringComparison.OrdinalIgnoreCase) || a.Equals("--deep", StringComparison.OrdinalIgnoreCase))
            {
                enableTriAnchor = true;
            }
            else if (a.Equals("--mft-size", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                if (int.TryParse(args[++i], out int parsedMft))
                    mftSizeMb = Math.Max(1, Math.Min(16, parsedMft));
            }
            else if (a.Equals("--algo", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                string al = args[++i].ToLowerInvariant();
                cipherAlgo = al switch
                {
                    "1" or "aes" or "aes-gcm" => CipherAlgorithm.Aes256Gcm,
                    "2" or "chacha" or "chacha20" => CipherAlgorithm.ChaCha20Poly1305,
                    _ => CipherAlgorithm.Aes256Gcm
                };
            }
            else if (a.Equals("--no-rec", StringComparison.OrdinalIgnoreCase))
            {
                keepRec = false;
            }
            else if (a.Equals("--rec", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                customRecPath = args[++i];
            }
            else if (a.Equals("--force", StringComparison.OrdinalIgnoreCase) || a.Equals("-f", StringComparison.OrdinalIgnoreCase))
            {
                force = true;
            }
            else if (a.Equals("--ro", StringComparison.OrdinalIgnoreCase))
            {
                readOnly = true;
            }
            else if (a.Equals("--relock", StringComparison.OrdinalIgnoreCase))
            {
                relock = true;
            }
            else if (!a.StartsWith("-") && targetPath == null)
            {
                targetPath = a;
            }
        }

        if (string.IsNullOrEmpty(targetPath))
        {
            PrintError("错误：未指定目标 VHDX 文件路径。");
            return 1;
        }

        targetPath = Path.GetFullPath(targetPath);

        try
        {
            return command switch
            {
                "lock" => ExecuteLock(targetPath, pin, headMb, enableTriAnchor, mftSizeMb, cipherAlgo, keepRec, customRecPath),
                "unlock" => ExecuteUnlock(targetPath, pin, customRecPath),
                "mount" => ExecuteMount(targetPath, pin, readOnly, headMb, enableTriAnchor, mftSizeMb, cipherAlgo, keepRec, customRecPath),
                "unmount" or "umount" => ExecuteUnmount(targetPath, relock, pin, headMb, enableTriAnchor, mftSizeMb, cipherAlgo, keepRec, customRecPath),
                "recover" => ExecuteRecover(targetPath, customRecPath, pin, force),
                "status" or "inspect" => ExecuteInspect(targetPath, customRecPath),
                _ => UnknownCommand(command)
            };
        }
        catch (Exception ex)
        {
            PrintError($"[失败] {ex.Message}");
            return 1;
        }
    }

    private static int ExecuteLock(string path, string? pin, uint headMb, bool enableTriAnchor, int mftSizeMb, CipherAlgorithm algo, bool keepRec, string? recPath)
    {
        pin ??= ReadPassword("请输入加锁密码 (PIN): ");
        if (string.IsNullOrWhiteSpace(pin))
        {
            PrintError("密码不能为空。");
            return 1;
        }

        var options = new VxLockOptions
        {
            HeadSize = headMb * 1024 * 1024,
            EnableTriAnchor = enableTriAnchor,
            MftSizeMb = mftSizeMb,
            CipherAlgo = algo,
            KeepRec = keepRec,
            CustomRecPath = recPath
        };

        string modeStr = enableTriAnchor ? "三锚点定向混淆 (Head + $MFT + Backup VBR)" : "单区连续模式";
        Console.WriteLine($"[锁定中] 正在对 {Path.GetFileName(path)} 执行混淆锁定 (模式: {modeStr}, 头部: {headMb} MB, 算法: {algo})...");
        var res = LockEngine.Lock(path, pin, options);

        PrintSuccess(res.Message ?? "锁定成功。");
        if (res.Anchors.Count > 0)
        {
            Console.WriteLine("[混淆锚点详情]");
            foreach (var anchor in res.Anchors)
            {
                Console.WriteLine($"  - {anchor}");
            }
        }

        if (keepRec && !string.IsNullOrEmpty(res.RecPath))
        {
            Console.WriteLine($"[灾难备份] 伴生恢复文件已生成 (全锚点保护): {res.RecPath}");
        }
        return 0;
    }

    private static int ExecuteUnlock(string path, string? pin, string? recPath)
    {
        pin ??= ReadPassword("请输入解锁密码 (PIN): ");
        if (string.IsNullOrWhiteSpace(pin))
        {
            PrintError("密码不能为空。");
            return 1;
        }

        var options = new VxLockOptions { CustomRecPath = recPath };
        Console.WriteLine($"[解锁中] 正在还原 {Path.GetFileName(path)}...");
        var res = LockEngine.Unlock(path, pin, options);

        PrintSuccess(res.Message ?? "解锁成功。");
        if (res.Anchors.Count > 0)
        {
            Console.WriteLine("[已还原锚点]");
            foreach (var anchor in res.Anchors)
            {
                Console.WriteLine($"  - {anchor}");
            }
        }
        return 0;
    }

    private static int ExecuteMount(string path, string? pin, bool readOnly, uint headMb, bool enableTriAnchor, int mftSizeMb, CipherAlgorithm algo, bool keepRec, string? recPath)
    {
        if (OperatingSystem.IsWindows() && !IsAdministrator())
        {
            PrintError("[权限不足] Windows 挂载虚拟磁盘 (AttachVirtualDisk) 需要管理员权限 (Win32 错误 1314: ERROR_PRIVILEGE_NOT_HELD)。");
            PrintError("提示：请使用管理员身份运行终端（如使用 sudo / gsudo，或右键“以管理员身份运行”PowerShell）后再执行 mount 命令。");
            
            var check = LockEngine.Inspect(path, recPath);
            if (check.Status == VhdxStatus.Locked)
            {
                Console.WriteLine("[安全保护] 为防止数据裸露，未执行任何解锁操作，该 VHDX 依然处于锁定保护状态。");
            }
            return 1;
        }

        var inspect = LockEngine.Inspect(path, recPath);
        bool wasLocked = (inspect.Status == VhdxStatus.Locked);

        if (wasLocked)
        {
            Console.WriteLine("[检测到锁定] 虚拟磁盘处于锁定状态，正在先执行解锁...");
            int unlockRes = ExecuteUnlock(path, pin, recPath);
            if (unlockRes != 0) return unlockRes;
        }

        Console.WriteLine($"[挂载中] 正在挂载虚拟磁盘: {Path.GetFileName(path)}...");
        try
        {
            string devicePath = VirtDiskNative.Mount(path, readOnly);
            PrintSuccess($"[挂载成功] 设备路径: {devicePath}");

            System.Threading.Thread.Sleep(800);
            Console.WriteLine("已完成虚拟磁盘挂载，请在 Windows“此电脑”中查看对应盘符。");
            return 0;
        }
        catch (Exception ex)
        {
            PrintError($"[挂载失败] {ex.Message}");
            if (wasLocked && !string.IsNullOrEmpty(pin))
            {
                Console.WriteLine("[自动回滚] 挂载失败，正在重新执行锁定以防止数据裸露...");
                try
                {
                    var rollbackOpt = new VxLockOptions
                    {
                        HeadSize = headMb * 1024 * 1024,
                        EnableTriAnchor = enableTriAnchor,
                        MftSizeMb = mftSizeMb,
                        CipherAlgo = algo,
                        KeepRec = keepRec,
                        CustomRecPath = recPath
                    };
                    LockEngine.Lock(path, pin, rollbackOpt);
                    Console.WriteLine("[回滚成功] 虚拟磁盘已重新安全加锁。");
                }
                catch (Exception rEx)
                {
                    PrintError($"[回滚失败] 自动重新加锁失败: {rEx.Message}。当前磁盘处于解锁状态，请手动执行 lock 命令加锁！");
                }
            }
            return 1;
        }
    }

    private static int ExecuteUnmount(string path, bool relock, string? pin, uint headMb, bool enableTriAnchor, int mftSizeMb, CipherAlgorithm algo, bool keepRec, string? recPath)
    {
        Console.WriteLine($"[卸载中] 正在卸载虚拟磁盘: {Path.GetFileName(path)}...");
        VirtDiskNative.Unmount(path);
        PrintSuccess("虚拟磁盘已安全分离卸载。");

        if (relock)
        {
            Console.WriteLine("[自动加锁] 正在重新执行锁定...");
            return ExecuteLock(path, pin, headMb, enableTriAnchor, mftSizeMb, algo, keepRec, recPath);
        }
        return 0;
    }

    private static int ExecuteRecover(string path, string? recPath, string? pin, bool force)
    {
        string resolvedRecPath = VhdxLockEngine.ResolveBackupPath(path, recPath);
        if (!File.Exists(resolvedRecPath))
        {
            PrintError($"未找到备份恢复文件: {resolvedRecPath}");
            return 1;
        }

        pin ??= ReadPassword("请输入恢复密码 (PIN): ");
        if (string.IsNullOrWhiteSpace(pin))
        {
            PrintError("密码不能为空。");
            return 1;
        }

        Console.WriteLine($"[灾难自愈] 正在从 {Path.GetFileName(resolvedRecPath)} 恢复原磁盘结构...");
        var res = RecoveryEngine.RecoverFromRec(path, resolvedRecPath, pin, force);
        PrintSuccess(res.Message ?? "自愈恢复完成！");
        if (res.Anchors.Count > 0)
        {
            Console.WriteLine("[已恢复锚点详情]");
            foreach (var anchor in res.Anchors)
            {
                Console.WriteLine($"  - {anchor}");
            }
        }
        return 0;
    }

    private static int ExecuteInspect(string path, string? recPath)
    {
        var res = LockEngine.Inspect(path, recPath);
        Console.WriteLine("========================================");
        Console.WriteLine($"文件路径 : {res.FilePath}");
        Console.WriteLine($"文件大小 : {res.FileSize:N0} 字节 ({res.FileSize / (1024.0 * 1024 * 1024):F2} GB)");
        Console.WriteLine($"当前状态 : {FormatStatus(res.Status)}");
        Console.WriteLine($"伴生备份 : {(res.HasRecFile ? $"存在 ({res.RecFilePath})" : "无")}");

        if (res.Header != null)
        {
            var h = res.Header;
            var dt = DateTimeOffset.FromUnixTimeMilliseconds(h.LockTimestampUtc).ToLocalTime();
            Console.WriteLine($"--- 锁定元数据 ---");
            Console.WriteLine($"协议版本 : {h.Version}");
            Console.WriteLine($"防护模式 : {(h.IsTriAnchor ? "★ 策略 D: 三锚点定向混淆 (Head + $MFT + Backup VBR)" : "单区连续模式")}");
            Console.WriteLine($"锚点数量 : {h.AnchorCount}");
            Console.WriteLine($"加密算法 : {h.CipherAlgo}");
            Console.WriteLine($"压缩算法 : {h.CompressAlgo}");
            Console.WriteLine($"头部范围 : {h.HeadSize / (1024 * 1024)} MB");
            Console.WriteLine($"密文大小 : {h.CipherPayloadLen:N0} 字节 ({h.CipherPayloadLen / 1024.0:F2} KB)");
            Console.WriteLine($"加锁时间 : {dt:yyyy-MM-dd HH:mm:ss}");
        }

        if (!string.IsNullOrEmpty(res.ErrorMessage))
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"状态附注 : {res.ErrorMessage}");
            Console.ResetColor();
        }
        Console.WriteLine("========================================");
        return 0;
    }

    private static bool IsAdministrator()
    {
        if (!OperatingSystem.IsWindows()) return true;
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static string FormatStatus(VhdxStatus status)
    {
        return status switch
        {
            VhdxStatus.NormalVhdx => "正常 VHDX 镜像 (未锁定)",
            VhdxStatus.Locked => "已锁定 (VxLock 保护中)",
            VhdxStatus.InUse => "正在被系统使用 / 已挂载",
            VhdxStatus.NotFound => "文件不存在",
            VhdxStatus.Corrupted => "未识别 / 文件已损坏",
            _ => status.ToString()
        };
    }

    private static string ReadPassword(string prompt)
    {
        Console.Write(prompt);
        var sb = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                break;
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0)
                {
                    sb.Remove(sb.Length - 1, 1);
                    Console.Write("\b \b");
                }
            }
            else if (!char.IsControl(key.KeyChar))
            {
                sb.Append(key.KeyChar);
                Console.Write("*");
            }
        }
        return sb.ToString();
    }

    private static void PrintSuccess(string message)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine(message);
        Console.ResetColor();
    }

    private static void PrintError(string message)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine(message);
        Console.ResetColor();
    }

    private static int UnknownCommand(string command)
    {
        PrintError($"未知命令: {command}，请使用 --help 查看支持的命令。");
        return 1;
    }

    private static void PrintHelp()
    {
        Console.WriteLine($"""
{BuildInfo.FullVersionString}
高性能 VHDX 结构混淆锁与安全挂载工具 (策略 D 三锚点定向混淆)

用法:
  vxlock <command> <target.vhdx> [options]

核心命令:
  lock <vhdx>       混淆锁定 VHDX 关键结构（默认启用三锚点：Head 24MB + $MFT 2MB + Backup VBR）
  unlock <vhdx>     还原 VHDX 所有锚点结构
  mount <vhdx>      挂载虚拟磁盘（若未解锁则自动先解锁再挂载，需要管理员权限）
  unmount <vhdx>    安全卸载分离虚拟磁盘
  recover <vhdx>    使用伴生 .bin 灾难恢复包强制自愈恢复原文件全部锚点
  status <vhdx>     查看指定 VHDX 的锁定状态与元数据

常用选项:
  --pin <password>  指定加解密密码（省略时支持控制台安全隐藏交互输入）
  --head <MB>       指定头部锁定范围（单位 MB，默认 24MB，覆盖引导、GPT、MSR 与主 VBR）
  --tri-anchor      启用三锚点防护模式 (默认开启：破坏 Head + 定向狙杀 $MFT + 抹除 Backup VBR)
  --single-anchor   降级为仅混淆头部单一区域
  --mft-size <MB>   指定 $MFT 混淆大小（默认 2MB，覆盖 2048 个 MFT Records）
  --algo <1|2>      指定加密算法：1=aes-gcm (默认硬件加速), 2=chacha20
  --no-rec          加锁时不生成伴生 .bin 备份文件
  --rec <rec_path>  指定自定义 .bin 备份恢复文件路径
  --relock          在 unmount 成功后自动重新加锁
  --ro              挂载为只读模式
  --force           强制覆盖恢复

示例:
  vxlock lock E:\Temp\disk.vhdx --pin 123456
  vxlock status E:\Temp\disk.vhdx
  vxlock unlock E:\Temp\disk.vhdx --pin 123456
  vxlock mount E:\Temp\disk.vhdx --pin 123456
  vxlock unmount E:\Temp\disk.vhdx --relock --pin 123456
  vxlock recover E:\Temp\disk.vhdx --pin 123456
""");
    }
}
