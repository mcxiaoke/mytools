using System.Buffers.Binary;
using System.Text;

namespace VxLock.Core.Model;

/// <summary>
/// 512 字节标准定长可扩展锁定头
/// </summary>
public sealed class LockedHeader
{
    public const int Size = 512;
    public static readonly byte[] MagicBytes = "VHDXLOCK"u8.ToArray();
    public const ushort CurrentVersion = 1;

    public ushort Version { get; set; } = CurrentVersion;
    public ushort HeaderSize { get; set; } = Size;
    public CipherAlgorithm CipherAlgo { get; set; } = CipherAlgorithm.Aes256Gcm;
    public CompressionAlgorithm CompressAlgo { get; set; } = CompressionAlgorithm.Zlib;
    public uint HeadSize { get; set; } = 8 * 1024 * 1024; // 默认 8MB
    public uint CipherPayloadLen { get; set; }
    public uint OriginalDataLen { get; set; }
    public byte[] Salt { get; set; } = new byte[32];
    public byte[] Nonce { get; set; } = new byte[12];
    public byte[] AuthTag { get; set; } = new byte[16];
    public byte[] OriginalSha256 { get; set; } = new byte[32];
    public long LockTimestampUtc { get; set; }
    public ulong Flags { get; set; }
    public byte[] Reserved { get; set; } = new byte[376];

    public byte[] Serialize()
    {
        byte[] buffer = new byte[Size];
        Span<byte> span = buffer;

        MagicBytes.CopyTo(span.Slice(0x000, 8));
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(0x008, 2), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(0x00A, 2), HeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(0x00C, 2), (ushort)CipherAlgo);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(0x00E, 2), (ushort)CompressAlgo);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0x010, 4), HeadSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0x014, 4), CipherPayloadLen);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0x018, 4), OriginalDataLen);
        
        Salt.AsSpan(0, Math.Min(32, Salt.Length)).CopyTo(span.Slice(0x01C, 32));
        Nonce.AsSpan(0, Math.Min(12, Nonce.Length)).CopyTo(span.Slice(0x03C, 12));
        AuthTag.AsSpan(0, Math.Min(16, AuthTag.Length)).CopyTo(span.Slice(0x048, 16));
        OriginalSha256.AsSpan(0, Math.Min(32, OriginalSha256.Length)).CopyTo(span.Slice(0x058, 32));
        
        BinaryPrimitives.WriteInt64LittleEndian(span.Slice(0x078, 8), LockTimestampUtc);
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(0x080, 8), Flags);

        if (Reserved != null && Reserved.Length > 0)
        {
            Reserved.AsSpan(0, Math.Min(376, Reserved.Length)).CopyTo(span.Slice(0x088, 376));
        }

        return buffer;
    }

    public static LockedHeader Deserialize(ReadOnlySpan<byte> span)
    {
        if (span.Length < Size)
            throw new ArgumentException($"数据长度不足 {Size} 字节，无法解析 LockedHeader。");

        if (!span.Slice(0, 8).SequenceEqual(MagicBytes))
            throw new FormatException("无效的魔数签名，该文件未被 VxLock 锁定或头部已损坏。");

        var header = new LockedHeader
        {
            Version = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(0x008, 2)),
            HeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(0x00A, 2)),
            CipherAlgo = (CipherAlgorithm)BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(0x00C, 2)),
            CompressAlgo = (CompressionAlgorithm)BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(0x00E, 2)),
            HeadSize = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0x010, 4)),
            CipherPayloadLen = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0x014, 4)),
            OriginalDataLen = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(0x018, 4))
        };

        span.Slice(0x01C, 32).CopyTo(header.Salt);
        span.Slice(0x03C, 12).CopyTo(header.Nonce);
        span.Slice(0x048, 16).CopyTo(header.AuthTag);
        span.Slice(0x058, 32).CopyTo(header.OriginalSha256);

        header.LockTimestampUtc = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(0x078, 8));
        header.Flags = BinaryPrimitives.ReadUInt64LittleEndian(span.Slice(0x080, 8));

        span.Slice(0x088, 376).CopyTo(header.Reserved);

        return header;
    }

    public static bool HasMagic(ReadOnlySpan<byte> span)
    {
        return span.Length >= 8 && span.Slice(0, 8).SequenceEqual(MagicBytes);
    }
}
