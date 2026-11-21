using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using VxLock.Core.Analysis;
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
            Version = 2,
            HeaderSize = 512,
            CipherAlgo = CipherAlgorithm.ChaCha20Poly1305,
            CompressAlgo = CompressionAlgorithm.Zlib,
            HeadSize = 24 * 1024 * 1024,
            CipherPayloadLen = 123456,
            OriginalDataLen = 8388608,
            LockTimestampUtc = 1700000000000L,
            Flags = (ulong)HeaderFlags.TriAnchorMode,
            AnchorCount = 3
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
        Assert.Equal(header.AnchorCount, deserialized.AnchorCount);
        Assert.True(deserialized.IsTriAnchor);
        Assert.Equal(header.Salt, deserialized.Salt);
        Assert.Equal(header.Nonce, deserialized.Nonce);
        Assert.Equal(header.AuthTag, deserialized.AuthTag);
        Assert.Equal(header.OriginalSha256, deserialized.OriginalSha256);
    }

    [Fact]
    public void AnchorBundle_PackUnpack_RoundtripsSuccessfully()
    {
        var anchors = new List<ObfuscationAnchor>
        {
            new()
            {
                Type = AnchorType.Head,
                PhysicalOffset = 0,
                Length = 1024,
                Data = RandomNumberGenerator.GetBytes(1024)
            },
            new()
            {
                Type = AnchorType.Mft,
                PhysicalOffset = 0x2B8AA000,
                Length = 2048,
                Data = RandomNumberGenerator.GetBytes(2048)
            },
            new()
            {
                Type = AnchorType.BackupVbr,
                PhysicalOffset = 0x801FFC00,
                Length = 512,
                Data = RandomNumberGenerator.GetBytes(512)
            }
        };

        byte[] packed = AnchorBundle.Pack(anchors);
        Assert.True(packed.Length > 0);

        bool ok = AnchorBundle.TryUnpack(packed, out var unpacked);
        Assert.True(ok);
        Assert.Equal(3, unpacked.Count);

        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(anchors[i].Type, unpacked[i].Type);
            Assert.Equal(anchors[i].PhysicalOffset, unpacked[i].PhysicalOffset);
            Assert.Equal(anchors[i].Length, unpacked[i].Length);
            Assert.Equal(anchors[i].Data, unpacked[i].Data);
        }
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
    public void Engine_LockUnlock_TriAnchor_Roundtrip_WithRecRecovery()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "vxlock_tri_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string dummyVhdx = Path.Combine(tempDir, "test_tri.vhdx");
        string binPath = dummyVhdx + ".bin";

        try
        {
            // 创建一个 40MB 的模拟 VHDX 容器，内嵌 GPT + NTFS 卷结构
            // 0 ~ 4MB: VHDX Header + BAT
            // 4MB ~ 4.016MB: GPT Header & Basic Data Partition Entry (StartingLBA = 32768 => 20MB 处)
            // 20MB: NTFS VBR (包含 OEM 'NTFS    ', MftStartLcn 指向 30MB 处)
            // 30MB: $MFT (包含 'FILE' 签名)
            // 39MB: Backup VBR
            int totalMb = 40;
            byte[] fileBytes = new byte[totalMb * 1024 * 1024];

            // 1. VHDX 标识符
            "vhdxfile"u8.CopyTo(fileBytes.AsSpan(0, 8));

            // 2. 模拟 4MB 处的 GPT
            long gptOffset = 4 * 1024 * 1024;
            // LBA 1 (gptOffset + 512): GPT Header
            "EFI PART"u8.CopyTo(fileBytes.AsSpan((int)gptOffset + 512, 8));
            BinaryPrimitives.WriteUInt32LittleEndian(fileBytes.AsSpan((int)gptOffset + 512 + 80, 4), 16); // 16 entries
            BinaryPrimitives.WriteUInt32LittleEndian(fileBytes.AsSpan((int)gptOffset + 512 + 84, 4), 128); // 128 bytes each

            // LBA 2 (gptOffset + 1024): Basic Data Partition Entry
            // Basic Data GUID: ebd0a0a2-b9e5-4433-87c0-68b6b72699c7
            byte[] basicDataGuid = [0xA2, 0xA0, 0xD0, 0xEB, 0xE5, 0xB9, 0x33, 0x44, 0x87, 0xC0, 0x68, 0xB6, 0xB7, 0x26, 0x99, 0xC7];
            basicDataGuid.CopyTo(fileBytes.AsSpan((int)gptOffset + 1024, 16));
            ulong startLba = 32768; // 20MB (4MB payload base + 16MB MSR)
            ulong endLba = (ulong)((39 * 1024 * 1024 - 4 * 1024 * 1024) / 512); // ~39MB
            BinaryPrimitives.WriteUInt64LittleEndian(fileBytes.AsSpan((int)gptOffset + 1024 + 32, 8), startLba);
            BinaryPrimitives.WriteUInt64LittleEndian(fileBytes.AsSpan((int)gptOffset + 1024 + 40, 8), endLba);

            // 3. 20MB 处的 NTFS VBR
            long vbrOffset = 20 * 1024 * 1024;
            "NTFS    "u8.CopyTo(fileBytes.AsSpan((int)vbrOffset + 3, 8));
            BinaryPrimitives.WriteUInt16LittleEndian(fileBytes.AsSpan((int)vbrOffset + 11, 2), 512); // 512 B/sector
            fileBytes[(int)vbrOffset + 13] = 8; // 8 sectors/cluster = 4KB
            // MFT 起始簇号指向 30MB 处： (30MB - 20MB) / 4KB = 10MB / 4KB = 2560 簇
            long mftLcn = 2560;
            BinaryPrimitives.WriteInt64LittleEndian(fileBytes.AsSpan((int)vbrOffset + 48, 8), mftLcn);

            // 4. 30MB 处的 $MFT
            long mftPhysOffset = 30 * 1024 * 1024;
            "FILE"u8.CopyTo(fileBytes.AsSpan((int)mftPhysOffset, 4));
            "MFTRecordZero"u8.CopyTo(fileBytes.AsSpan((int)mftPhysOffset + 16, 13));

            // 5. 39MB 处的 Backup VBR
            long backupVbrOffset = gptOffset + (long)(endLba * 512);
            "NTFS    "u8.CopyTo(fileBytes.AsSpan((int)backupVbrOffset + 3, 8));

            File.WriteAllBytes(dummyVhdx, fileBytes);
            byte[] originalSha = SHA256.HashData(fileBytes);

            var engine = new VhdxLockEngine();
            var recovery = new RecoveryEngine();
            string pin = "Pass@123456";

            // 1. Inspect before lock
            var ins1 = engine.Inspect(dummyVhdx);
            Assert.Equal(VhdxStatus.NormalVhdx, ins1.Status);

            // 2. Lock with Tri-Anchor enabled (Head 24MB, MFT 2MB, Backup VBR 512B)
            var lockOpt = new VxLockOptions
            {
                HeadSize = 24 * 1024 * 1024,
                EnableTriAnchor = true,
                CipherAlgo = CipherAlgorithm.Aes256Gcm,
                KeepRec = true
            };
            var lockRes = engine.Lock(dummyVhdx, pin, lockOpt);
            Assert.True(lockRes.Success);
            Assert.True(File.Exists(binPath));
            Assert.Equal(3, lockRes.Anchors.Count); // Head + MFT + BackupVBR

            // Verify file size is 100% untouched
            Assert.Equal(fileBytes.Length, new FileInfo(dummyVhdx).Length);

            // Verify status is now Locked
            var ins2 = engine.Inspect(dummyVhdx);
            Assert.Equal(VhdxStatus.Locked, ins2.Status);
            Assert.NotNull(ins2.Header);
            Assert.True(ins2.Header.IsTriAnchor);
            Assert.Equal(3, ins2.Header.AnchorCount);

            // Verify $MFT is now obliterated (FILE signature destroyed)
            byte[] mftCheck = new byte[4];
            using (var fs = new FileStream(dummyVhdx, FileMode.Open, FileAccess.Read))
            {
                fs.Seek(mftPhysOffset, SeekOrigin.Begin);
                fs.ReadExactly(mftCheck);
            }
            Assert.False(mftCheck.AsSpan().SequenceEqual("FILE"u8));

            // 3. Unlock with correct PIN
            var unlockRes = engine.Unlock(dummyVhdx, pin, lockOpt);
            Assert.True(unlockRes.Success);
            Assert.Equal(3, unlockRes.Anchors.Count);

            // Verify MFT FILE signature is 100% restored!
            using (var fs = new FileStream(dummyVhdx, FileMode.Open, FileAccess.Read))
            {
                fs.Seek(mftPhysOffset, SeekOrigin.Begin);
                fs.ReadExactly(mftCheck);
            }
            Assert.True(mftCheck.AsSpan().SequenceEqual("FILE"u8));

            // Verify full file SHA-256 is 100% identical
            byte[] unlockedBytes = File.ReadAllBytes(dummyVhdx);
            Assert.Equal(originalSha, SHA256.HashData(unlockedBytes));

            // 4. Test Disaster Recovery from .bin
            // Lock again
            engine.Lock(dummyVhdx, pin, lockOpt);
            Assert.True(File.Exists(binPath));

            // Corrupt file head to simulate power failure
            using (var fs = new FileStream(dummyVhdx, FileMode.Open, FileAccess.Write))
            {
                byte[] garbage = new byte[1024 * 1024];
                fs.Write(garbage, 0, garbage.Length);
                fs.Flush();
            }

            Assert.Equal(VhdxStatus.Corrupted, engine.Inspect(dummyVhdx).Status);

            // Recover from .bin
            var recRes = recovery.RecoverFromRec(dummyVhdx, binPath, pin);
            Assert.True(recRes.Success);
            Assert.Equal(3, recRes.Anchors.Count);

            // Verify file is 100% fully recovered
            byte[] recBytes = File.ReadAllBytes(dummyVhdx);
            Assert.Equal(originalSha, SHA256.HashData(recBytes));
            Assert.Equal(VhdxStatus.NormalVhdx, engine.Inspect(dummyVhdx).Status);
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
