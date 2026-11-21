using System.Diagnostics;
using System.Security.Cryptography;
using VxLock.Core.Analysis;
using VxLock.Core.Compression;
using VxLock.Core.Crypto;
using VxLock.Core.Model;

namespace VxLock.Core.Engine;

public sealed class VhdxLockEngine
{
    private static readonly byte[] VhdxSignature = "vhdxfile"u8.ToArray();

    public static string ResolveBackupPath(string vhdxPath, string? customPath = null)
    {
        if (!string.IsNullOrEmpty(customPath)) return customPath;
        string defaultBin = vhdxPath + ".bin";
        string legacyRec = vhdxPath + ".rec";

        if (!File.Exists(defaultBin) && File.Exists(legacyRec))
            return legacyRec;

        return defaultBin;
    }

    public VhdxInspectResult Inspect(string vhdxPath, string? customRecPath = null)
    {
        string backupPath = ResolveBackupPath(vhdxPath, customRecPath);
        var result = new VhdxInspectResult
        {
            FilePath = vhdxPath,
            RecFilePath = backupPath,
            HasRecFile = File.Exists(backupPath)
        };

        if (!File.Exists(vhdxPath))
        {
            result.Status = VhdxStatus.NotFound;
            result.ErrorMessage = "指定的 VHDX 文件不存在。";
            return result;
        }

        try
        {
            var fi = new FileInfo(vhdxPath);
            result.FileSize = fi.Length;

            using var fs = new FileStream(vhdxPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] head512 = new byte[512];
            int read = fs.Read(head512, 0, 512);
            if (read < 512)
            {
                result.Status = VhdxStatus.Corrupted;
                result.ErrorMessage = "文件过小，不足 512 字节。";
                return result;
            }

            if (LockedHeader.HasMagic(head512))
            {
                result.Status = VhdxStatus.Locked;
                try
                {
                    result.Header = LockedHeader.Deserialize(head512);
                }
                catch (Exception ex)
                {
                    result.Status = VhdxStatus.Corrupted;
                    result.ErrorMessage = $"锁定头损坏: {ex.Message}";
                }
                return result;
            }

            if (head512.AsSpan(0, 8).SequenceEqual(VhdxSignature))
            {
                result.Status = VhdxStatus.NormalVhdx;
                return result;
            }

            result.Status = VhdxStatus.Corrupted;
            result.ErrorMessage = "未识别的头部特征（既非正常 VHDX 也非合法的 VxLock 锁定文件）。";
            return result;
        }
        catch (IOException ex) when (IsFileLocked(ex))
        {
            result.Status = VhdxStatus.InUse;
            result.ErrorMessage = "文件正在被使用（可能已被系统挂载或处于打开状态）。";
            return result;
        }
        catch (Exception ex)
        {
            result.Status = VhdxStatus.Corrupted;
            result.ErrorMessage = ex.Message;
            return result;
        }
    }

    public OperationResult Lock(string vhdxPath, string pin, VxLockOptions options)
    {
        var sw = Stopwatch.StartNew();
        var result = new OperationResult { TargetPath = vhdxPath };

        if (string.IsNullOrEmpty(pin))
            throw new ArgumentException("加锁密码（PIN）不能为空。");

        var inspection = Inspect(vhdxPath, options.CustomRecPath);
        if (inspection.Status == VhdxStatus.NotFound)
            throw new FileNotFoundException("文件不存在: " + vhdxPath);
        if (inspection.Status == VhdxStatus.InUse)
            throw new IOException("文件正被占用，请先在系统中卸载/分离该虚拟磁盘后再执行加锁。");
        if (inspection.Status == VhdxStatus.Locked)
            throw new InvalidOperationException("该文件已被锁定，无需重复加锁。");

        long fileLen = inspection.FileSize;
        if (fileLen < options.HeadSize)
            throw new InvalidOperationException($"文件总大小 ({fileLen} 字节) 小于指定的头部锁定范围 ({options.HeadSize} 字节)。");

        var anchors = new List<ObfuscationAnchor>();

        using (var fs = new FileStream(vhdxPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1024 * 1024))
        {
            // 1. 锚点 1: Head (0 ~ options.HeadSize)
            byte[] originalHead = new byte[options.HeadSize];
            fs.Seek(0, SeekOrigin.Begin);
            fs.ReadExactly(originalHead);
            anchors.Add(new ObfuscationAnchor
            {
                Type = AnchorType.Head,
                PhysicalOffset = 0,
                Length = (int)options.HeadSize,
                Data = originalHead
            });

            // 2. 锚点 2 & 3: 三锚点探测 ($MFT 与 Backup VBR)
            if (options.EnableTriAnchor)
            {
                var layout = NtfsLayoutDetector.Detect(fs, options.MftSizeMb);
                if (layout.IsNtfs)
                {
                    // 锚点 2: $MFT (主文件表)
                    if (layout.MftPhysicalOffset >= options.HeadSize && layout.MftPhysicalOffset < fs.Length)
                    {
                        int mftLen = (int)Math.Min(layout.MftSizeToLock, fs.Length - layout.MftPhysicalOffset);
                        byte[] mftData = new byte[mftLen];
                        fs.Seek(layout.MftPhysicalOffset, SeekOrigin.Begin);
                        fs.ReadExactly(mftData);

                        anchors.Add(new ObfuscationAnchor
                        {
                            Type = AnchorType.Mft,
                            PhysicalOffset = layout.MftPhysicalOffset,
                            Length = mftLen,
                            Data = mftData
                        });
                    }

                    // 锚点 3: Backup VBR (卷尾引导区)
                    if (layout.BackupVbrPhysicalOffset >= options.HeadSize && layout.BackupVbrPhysicalOffset + layout.VbrSize <= fs.Length)
                    {
                        byte[] vbrData = new byte[layout.VbrSize];
                        fs.Seek(layout.BackupVbrPhysicalOffset, SeekOrigin.Begin);
                        fs.ReadExactly(vbrData);

                        anchors.Add(new ObfuscationAnchor
                        {
                            Type = AnchorType.BackupVbr,
                            PhysicalOffset = layout.BackupVbrPhysicalOffset,
                            Length = layout.VbrSize,
                            Data = vbrData
                        });
                    }
                }
            }

            result.Anchors = anchors;

            // 3. 打包 AnchorBundle
            byte[] plainBundle = AnchorBundle.Pack(anchors);
            byte[] origSha256 = SHA256.HashData(plainBundle);

            // 4. 内存压缩
            byte[] compressedData = options.CompressAlgo == CompressionAlgorithm.Zlib
                ? FastCompressor.CompressZlib(plainBundle)
                : plainBundle;

            int cipherPayloadLen = compressedData.Length;

            // ★ 核心容量校验保护（防止极端高熵数据溢出）
            long requiredSpace = (long)LockedHeader.Size + cipherPayloadLen;
            if (requiredSpace > options.HeadSize)
            {
                throw new InvalidOperationException(
                    $"压缩加密载荷体积 ({requiredSpace} 字节) 超出预留头部空间 ({options.HeadSize} 字节)。操作已安全拒绝，原文件未作任何改动。");
            }

            // 5. 密钥派生与 AEAD 加密
            byte[] salt = RandomNumberGenerator.GetBytes(32);
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] key = KeyDerivation.DeriveKey(pin, salt, options.KdfIterations);

            var cipher = CipherFactory.Create(options.CipherAlgo);
            byte[] ciphertext = cipher.Encrypt(key, nonce, compressedData, null, out byte[] authTag);

            // 6. 组装 LockedHeader
            ulong flags = 0;
            if (anchors.Count > 1) flags |= (ulong)HeaderFlags.TriAnchorMode;
            if (options.KeepRec) flags |= 1UL;

            var header = new LockedHeader
            {
                CipherAlgo = options.CipherAlgo,
                CompressAlgo = options.CompressAlgo,
                HeadSize = options.HeadSize,
                CipherPayloadLen = (uint)cipherPayloadLen,
                OriginalDataLen = (uint)plainBundle.Length,
                Salt = salt,
                Nonce = nonce,
                AuthTag = authTag,
                OriginalSha256 = origSha256,
                LockTimestampUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Flags = flags,
                AnchorCount = (ushort)anchors.Count
            };

            byte[] serializedHeader = header.Serialize();

            // 7. 【WAL 安全屏障】第一阶段：原子写入灾难伴生恢复文件 target.vhdx.bin
            string recPath = options.CustomRecPath ?? (vhdxPath + ".bin");
            result.RecPath = recPath;

            string recTmpPath = recPath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                using (var recFs = new FileStream(recTmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    recFs.Write(serializedHeader, 0, serializedHeader.Length);
                    recFs.Write(ciphertext, 0, ciphertext.Length);
                    recFs.Flush(flushToDisk: true);
                }
                File.Move(recTmpPath, recPath, overwrite: true);
            }
            catch (Exception ex)
            {
                if (File.Exists(recTmpPath))
                {
                    try { File.Delete(recTmpPath); } catch { }
                }
                throw new IOException($"创建持久化灾难备份文件失败，操作中止以保护原文件: {ex.Message}", ex);
            }

            // 8. 第二阶段：原位修改 target.vhdx (多锚点写入与混淆)
            // 8.1 头部写入: LockedHeader + CipherPayload + CSPRNG
            byte[] headBuffer = new byte[options.HeadSize];
            serializedHeader.CopyTo(headBuffer, 0);
            ciphertext.CopyTo(headBuffer, LockedHeader.Size);

            int padStart = LockedHeader.Size + ciphertext.Length;
            int padLength = (int)options.HeadSize - padStart;
            if (padLength > 0)
            {
                RandomNumberGenerator.Fill(headBuffer.AsSpan(padStart, padLength));
            }

            fs.Seek(0, SeekOrigin.Begin);
            fs.Write(headBuffer, 0, headBuffer.Length);

            // 8.2 其余锚点覆写高质量 CSPRNG 伪随机数
            for (int i = 1; i < anchors.Count; i++)
            {
                var anchor = anchors[i];
                byte[] noise = RandomNumberGenerator.GetBytes(anchor.Length);
                fs.Seek(anchor.PhysicalOffset, SeekOrigin.Begin);
                fs.Write(noise, 0, noise.Length);
            }

            fs.Flush(flushToDisk: true);
        }

        sw.Stop();
        result.Success = true;
        result.ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds;

        string modeDesc = anchors.Count > 1
            ? $"三锚点防护模式 (Head {options.HeadSize / 1024 / 1024}MB + $MFT 2MB + Backup VBR)"
            : $"单区模式 (Head {options.HeadSize / 1024 / 1024}MB)";

        result.Message = $"锁定成功！处理模式: {modeDesc}，耗时: {result.ElapsedMilliseconds:F2} ms";
        return result;
    }

    public OperationResult Unlock(string vhdxPath, string pin, VxLockOptions options)
    {
        var sw = Stopwatch.StartNew();
        var result = new OperationResult { TargetPath = vhdxPath };

        if (string.IsNullOrEmpty(pin))
            throw new ArgumentException("解锁密码（PIN）不能为空。");

        var inspection = Inspect(vhdxPath, options.CustomRecPath);
        if (inspection.Status == VhdxStatus.NotFound)
            throw new FileNotFoundException("文件不存在: " + vhdxPath);
        if (inspection.Status == VhdxStatus.InUse)
            throw new IOException("文件正被占用，请先在系统中释放。");
        if (inspection.Status == VhdxStatus.NormalVhdx)
        {
            result.Success = true;
            result.Message = "该文件已处于正常解锁状态，无需操作。";
            return result;
        }

        if (inspection.Status != VhdxStatus.Locked || inspection.Header == null)
        {
            throw new InvalidOperationException("该文件不是合法的 VxLock 锁定文件，或者头部已损坏。若有 .bin 备份，请使用 recover 命令恢复。");
        }

        var header = inspection.Header;

        // 1. 读取密文载荷
        byte[] ciphertext = new byte[header.CipherPayloadLen];
        using (var fs = new FileStream(vhdxPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            fs.Seek(header.HeaderSize, SeekOrigin.Begin);
            fs.ReadExactly(ciphertext, 0, (int)header.CipherPayloadLen);
        }

        // 2. 密钥派生与 AEAD 解密认证
        byte[] key = KeyDerivation.DeriveKey(pin, header.Salt, options.KdfIterations);
        var cipher = CipherFactory.Create(header.CipherAlgo);

        byte[] decryptedCompressed;
        try
        {
            decryptedCompressed = cipher.Decrypt(key, header.Nonce, ciphertext, header.AuthTag, null);
        }
        catch (CryptographicException)
        {
            // ★ 密码错误安全屏障：直接报错退出，原盘未动分毫
            throw new UnauthorizedAccessException("解锁密码错误，或密文已被损坏/篡改。未对原文件执行任何写操作。");
        }

        // 3. 解压缩与完整性校验
        byte[] uncompressedData = header.CompressAlgo == CompressionAlgorithm.Zlib
            ? FastCompressor.DecompressZlib(decryptedCompressed)
            : decryptedCompressed;

        if (uncompressedData.Length != header.OriginalDataLen)
        {
            throw new InvalidDataException("解压缩后数据大小与元数据记录不符，操作已中止。");
        }

        byte[] computedSha256 = SHA256.HashData(uncompressedData);
        if (!computedSha256.AsSpan().SequenceEqual(header.OriginalSha256))
        {
            throw new InvalidDataException("数据完整性校验 (SHA-256) 失败，解密内容不合法，原文件未作修改。");
        }

        // 4. 解析锚点并原位写回还原
        using (var fs = new FileStream(vhdxPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1024 * 1024))
        {
            if (AnchorBundle.TryUnpack(uncompressedData, out var anchors))
            {
                result.Anchors = anchors;
                foreach (var anchor in anchors)
                {
                    fs.Seek(anchor.PhysicalOffset, SeekOrigin.Begin);
                    fs.Write(anchor.Data, 0, anchor.Length);
                }
            }
            else
            {
                // 向后兼容 v1 单区明文
                fs.Seek(0, SeekOrigin.Begin);
                fs.Write(uncompressedData, 0, uncompressedData.Length);
            }

            fs.Flush(flushToDisk: true);
        }

        // 5. 【双向防断电】：只有写回完全落盘后，才根据选项清理备份
        string backupPath = ResolveBackupPath(vhdxPath, options.CustomRecPath);
        if (!options.KeepRecAfterUnlock && File.Exists(backupPath))
        {
            try { File.Delete(backupPath); } catch { }
        }

        sw.Stop();
        result.Success = true;
        result.ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds;

        string restoreDesc = result.Anchors.Count > 1
            ? $"已还原 {result.Anchors.Count} 个混淆锚点结构 (共 {(uncompressedData.Length) / 1024.0 / 1024.0:F1} MB 原始数据)"
            : $"已还原 {uncompressedData.Length / (1024 * 1024)} MB 原始头部结构";

        result.Message = $"解锁成功！{restoreDesc}，耗时: {result.ElapsedMilliseconds:F2} ms";
        return result;
    }

    private static bool IsFileLocked(IOException exception)
    {
        int errorCode = exception.HResult & 0xFFFF;
        return errorCode is 32 or 33; // ERROR_SHARING_VIOLATION or ERROR_LOCK_VIOLATION
    }
}
