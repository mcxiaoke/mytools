namespace VxLock.Core.Model;

public sealed class VxLockOptions
{
    /// <summary>头部锁定区域大小（字节），默认 24MB (覆盖 VHDX + GPT + MSR + NTFS VBR)</summary>
    public uint HeadSize { get; set; } = 24 * 1024 * 1024;

    /// <summary>是否启用三锚点精准定向混淆 (Head + $MFT + BackupVbr)</summary>
    public bool EnableTriAnchor { get; set; } = true;

    /// <summary>混淆 $MFT 的大小（MB），默认 2 MB (覆盖 2048 个 MFT Records)</summary>
    public int MftSizeMb { get; set; } = 2;

    /// <summary>加密算法</summary>
    public CipherAlgorithm CipherAlgo { get; set; } = CipherAlgorithm.Aes256Gcm;

    /// <summary>压缩算法</summary>
    public CompressionAlgorithm CompressAlgo { get; set; } = CompressionAlgorithm.Zlib;

    /// <summary>是否在同目录保留 .bin 灾难恢复文件</summary>
    public bool KeepRec { get; set; } = true;

    /// <summary>自定义备份恢复文件路径（留空则默认 同目录/xxx.vhdx.bin）</summary>
    public string? CustomRecPath { get; set; }

    /// <summary>解锁后是否保留备份文件（默认 false：解锁成功后安全清理临时备份）</summary>
    public bool KeepRecAfterUnlock { get; set; } = false;

    /// <summary>PBKDF2 迭代次数</summary>
    public int KdfIterations { get; set; } = 100_000;
}

public sealed class VhdxInspectResult
{
    public string FilePath { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public VhdxStatus Status { get; set; }
    public LockedHeader? Header { get; set; }
    public string? RecFilePath { get; set; }
    public bool HasRecFile { get; set; }
    public string? ErrorMessage { get; set; }
}

public sealed class OperationResult
{
    public bool Success { get; set; }
    public string TargetPath { get; set; } = string.Empty;
    public string? RecPath { get; set; }
    public string? Message { get; set; }
    public double ElapsedMilliseconds { get; set; }
    public List<ObfuscationAnchor> Anchors { get; set; } = [];
}
