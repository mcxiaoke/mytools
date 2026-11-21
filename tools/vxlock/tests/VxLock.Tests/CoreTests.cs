using System.Security.Cryptography;
using VxLock.Core.Compression;
using VxLock.Core.Crypto;
using VxLock.Core.Engine;
using VxLock.Core.Model;
using Xunit;

namespace VxLock.Tests;

public class CoreTests
{
    [Fact]
    public void LockedHeader_SerializeDeserialize_PreservesAllFields()
    {
        var header = new LockedHeader
        {
            Version = 1,
            HeaderSize = 512,
            CipherAlgo = CipherAlgorithm.ChaCha20Poly1305,
            CompressAlgo = CompressionAlgorithm.Zlib,
            HeadSize = 8 * 1024 * 1024,
            CipherPayloadLen = 123456,
            OriginalDataLen = 8388608,
            LockTimestampUtc = 1700000000000L,
            Flags = 1
        };

        RandomNumberGenerator.Fill(header.Salt);
        RandomNumberGenerator.Fill(header.Nonce);
        RandomNumberGenerator.Fill(header.AuthTag);
        RandomNumberGenerator.Fill(header.OriginalSha256);

        byte[] serialized = header.Serialize();
        Assert.Equal(512, serialized.Length);
        Assert.True(LockedHeader.HasMagic(serialized));

        var deserialized = LockedHeader.Deserialize(serialized);
        Assert.Equal(header.Version, deserialized.Version);
        Assert.Equal(header.HeaderSize, deserialized.HeaderSize);
        Assert.Equal(header.CipherAlgo, deserialized.CipherAlgo);
        Assert.Equal(header.CompressAlgo, deserialized.CompressAlgo);
        Assert.Equal(header.HeadSize, deserialized.HeadSize);
        Assert.Equal(header.CipherPayloadLen, deserialized.CipherPayloadLen);
        Assert.Equal(header.OriginalDataLen, deserialized.OriginalDataLen);
        Assert.Equal(header.LockTimestampUtc, deserialized.LockTimestampUtc);
        Assert.Equal(header.Flags, deserialized.Flags);
        Assert.Equal(header.Salt, deserialized.Salt);
        Assert.Equal(header.Nonce, deserialized.Nonce);
        Assert.Equal(header.AuthTag, deserialized.AuthTag);
        Assert.Equal(header.OriginalSha256, deserialized.OriginalSha256);
    }

    [Theory]
    [InlineData(CipherAlgorithm.Aes256Gcm)]
    [InlineData(CipherAlgorithm.ChaCha20Poly1305)]
    public void Cipher_EncryptDecrypt_RoundtripsSuccessfully(CipherAlgorithm algo)
    {
        var cipher = CipherFactory.Create(algo);
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] plaintext = "Hello VxLock Secure VHDX Engine!"u8.ToArray();

        byte[] ciphertext = cipher.Encrypt(key, nonce, plaintext, null, out byte[] tag);
        Assert.Equal(plaintext.Length, ciphertext.Length);
        Assert.Equal(16, tag.Length);

        byte[] decrypted = cipher.Decrypt(key, nonce, ciphertext, tag, null);
        Assert.Equal(plaintext, decrypted);

        // Wrong password / wrong key test
        byte[] wrongKey = RandomNumberGenerator.GetBytes(32);
        Assert.ThrowsAny<CryptographicException>(() =>
            cipher.Decrypt(wrongKey, nonce, ciphertext, tag, null));
    }

    [Fact]
    public void FastCompressor_Zlib_RoundtripsSuccessfully()
    {
        byte[] raw = new byte[1024 * 1024]; // 1MB with lots of zeroes and repetition
        for (int i = 0; i < raw.Length; i += 4096)
        {
            "TestVHDXBlockMetadata"u8.CopyTo(raw.AsSpan(i));
        }

        byte[] compressed = FastCompressor.CompressZlib(raw);
        Assert.True(compressed.Length < raw.Length / 10); // Compressed significantly

        byte[] decompressed = FastCompressor.DecompressZlib(compressed);
        Assert.Equal(raw, decompressed);
    }

    [Fact]
    public void Engine_LockUnlock_Roundtrip_WithRecRecovery()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "vxlock_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string dummyVhdx = Path.Combine(tempDir, "test.vhdx");
        string binPath = dummyVhdx + ".bin";

        try
        {
            // 创建一个 16MB 的模拟 VHDX 文件（前 8 字节为 vhdxfile 签名）
            byte[] fileBytes = new byte[16 * 1024 * 1024];
            "vhdxfile"u8.CopyTo(fileBytes.AsSpan(0, 8));
            for (int i = 8; i < fileBytes.Length; i += 8192)
            {
                "VHDXDummyDataSector"u8.CopyTo(fileBytes.AsSpan(i));
            }
            File.WriteAllBytes(dummyVhdx, fileBytes);
            byte[] originalSha = SHA256.HashData(fileBytes);

            var engine = new VhdxLockEngine();
            var recovery = new RecoveryEngine();
            string pin = "Pass@123456";

            // 1. Inspect
            var ins1 = engine.Inspect(dummyVhdx);
            Assert.Equal(VhdxStatus.NormalVhdx, ins1.Status);

            // 2. Lock (8MB, AES-GCM)
            var lockOpt = new VxLockOptions
            {
                HeadSize = 8 * 1024 * 1024,
                CipherAlgo = CipherAlgorithm.Aes256Gcm,
                KeepRec = true
            };
            var lockRes = engine.Lock(dummyVhdx, pin, lockOpt);
            Assert.True(lockRes.Success);
            Assert.True(File.Exists(binPath));

            // Verify status is now Locked
            var ins2 = engine.Inspect(dummyVhdx);
            Assert.Equal(VhdxStatus.Locked, ins2.Status);
            Assert.NotNull(ins2.Header);
            Assert.Equal(8 * 1024 * 1024U, ins2.Header.HeadSize);

            // Verify file size is 100% untouched
            Assert.Equal(fileBytes.Length, new FileInfo(dummyVhdx).Length);

            // 3. Test wrong password
            Assert.Throws<UnauthorizedAccessException>(() =>
                engine.Unlock(dummyVhdx, "WrongPassword", lockOpt));

            // 4. Test Disaster Recovery Simulation:
            // 假设写原文件中断电，人为把前 1MB 覆盖为垃圾乱码
            using (var fs = new FileStream(dummyVhdx, FileMode.Open, FileAccess.Write))
            {
                byte[] junk = new byte[1024 * 1024];
                fs.Write(junk, 0, junk.Length);
                fs.Flush();
            }

            var insCorrupted = engine.Inspect(dummyVhdx);
            Assert.Equal(VhdxStatus.Corrupted, insCorrupted.Status);

            // 从 .bin 灾难恢复！
            var recRes = recovery.RecoverFromRec(dummyVhdx, binPath, pin);
            Assert.True(recRes.Success);

            // 恢复后检查整文件哈希是否 100% 满血复原
            byte[] recoveredBytes = File.ReadAllBytes(dummyVhdx);
            Assert.Equal(originalSha, SHA256.HashData(recoveredBytes));

            // 再次验证 Status 已经恢复为 NormalVhdx
            var insRestored = engine.Inspect(dummyVhdx);
            Assert.Equal(VhdxStatus.NormalVhdx, insRestored.Status);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
