using System.Diagnostics;
using System.Security.Cryptography;
using VxLock.Core.Compression;
using VxLock.Core.Crypto;
using VxLock.Core.Model;

namespace VxLock.Core.Engine;

public sealed class RecoveryEngine
{
    public OperationResult RecoverFromRec(string vhdxPath, string? recPath, string pin, bool force = false, int kdfIterations = 100_000)
    {
        var sw = Stopwatch.StartNew();

        string resolvedRecPath = VhdxLockEngine.ResolveBackupPath(vhdxPath, recPath);
        var result = new OperationResult { TargetPath = vhdxPath, RecPath = resolvedRecPath };

        if (!File.Exists(resolvedRecPath))
            throw new FileNotFoundException("灾难恢复备份文件不存在: " + resolvedRecPath);
        if (!File.Exists(vhdxPath))
            throw new FileNotFoundException("目标 VHDX 文件不存在: " + vhdxPath);

        // 1. 读取备份文件的头部 512 字节
        byte[] recHeadBytes = new byte[LockedHeader.Size];
        byte[] ciphertext;
        LockedHeader header;

        using (var fs = new FileStream(resolvedRecPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (fs.Length < LockedHeader.Size)
                throw new InvalidDataException("备份文件损坏：尺寸不足 512 字节。");

            fs.ReadExactly(recHeadBytes, 0, LockedHeader.Size);
            header = LockedHeader.Deserialize(recHeadBytes);

            long expectedPayload = header.CipherPayloadLen;
            if (fs.Length < LockedHeader.Size + expectedPayload)
                throw new InvalidDataException("备份文件损坏：密文数据不完整。");

            ciphertext = new byte[expectedPayload];
            fs.ReadExactly(ciphertext, 0, (int)expectedPayload);
        }

        // 2. 派生密钥与 AEAD 解密认证
        byte[] key = KeyDerivation.DeriveKey(pin, header.Salt, kdfIterations);
        var cipher = CipherFactory.Create(header.CipherAlgo);

        byte[] decryptedCompressed;
        try
        {
            decryptedCompressed = cipher.Decrypt(key, header.Nonce, ciphertext, header.AuthTag, null);
        }
        catch (CryptographicException)
        {
            throw new UnauthorizedAccessException("恢复密码错误，或备份文件已被损坏。未对目标文件执行写入。");
        }

        // 3. 解压缩与 SHA-256 校验
        byte[] originalHead = header.CompressAlgo == CompressionAlgorithm.Zlib
            ? FastCompressor.DecompressZlib(decryptedCompressed)
            : decryptedCompressed;

        if (originalHead.Length != header.OriginalDataLen)
        {
            throw new InvalidDataException("解压缩后数据大小与元数据记录不符，恢复中止。");
        }

        byte[] computedSha256 = SHA256.HashData(originalHead);
        if (!computedSha256.AsSpan().SequenceEqual(header.OriginalSha256))
        {
            throw new InvalidDataException("恢复数据完整性校验 (SHA-256) 失败，解密内容不合法！");
        }

        // 4. 写入目标 VHDX
        using (var fs = new FileStream(vhdxPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            fs.Seek(0, SeekOrigin.Begin);
            fs.Write(originalHead, 0, originalHead.Length);
            fs.Flush(flushToDisk: true);
        }

        sw.Stop();
        result.Success = true;
        result.ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds;
        result.Message = $"灾难自愈成功！已从 {Path.GetFileName(resolvedRecPath)} 还原 {originalHead.Length / (1024 * 1024)} MB 原始结构，耗时: {result.ElapsedMilliseconds:F2} ms";
        return result;
    }
}
