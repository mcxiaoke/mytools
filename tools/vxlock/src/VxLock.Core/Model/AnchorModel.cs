using System.Buffers.Binary;

namespace VxLock.Core.Model;

public enum AnchorType : byte
{
    Head = 0,
    Mft = 1,
    BackupVbr = 2,
    Custom = 3
}

public sealed class ObfuscationAnchor
{
    public AnchorType Type { get; set; }
    public long PhysicalOffset { get; set; }
    public int Length { get; set; }
    public byte[] Data { get; set; } = [];

    public override string ToString() =>
        $"[Anchor: {Type}, Offset=0x{PhysicalOffset:X8} ({PhysicalOffset / 1024.0 / 1024.0:F2} MB), Len={Length:N0} bytes]";
}

public static class AnchorBundle
{
    public const uint BundleMagic = 0x584C4B50; // "XLKP" in Little Endian ('P','K','L','X')

    public static byte[] Pack(IReadOnlyList<ObfuscationAnchor> anchors)
    {
        ArgumentNullException.ThrowIfNull(anchors);

        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);

        // Header
        writer.Write(BundleMagic);                        // 4 bytes
        writer.Write((ushort)anchors.Count);              // 2 bytes
        writer.Write((ushort)0);                          // 2 bytes reserved

        foreach (var anchor in anchors)
        {
            writer.Write((byte)anchor.Type);              // 1 byte
            writer.Write((byte)0);                        // 1 byte reserved
            writer.Write((ushort)0);                      // 2 bytes reserved
            writer.Write(anchor.PhysicalOffset);          // 8 bytes (long)
            writer.Write(anchor.Length);                  // 4 bytes (int)
            writer.Write(anchor.Data);                    // Data bytes
        }

        writer.Flush();
        return ms.ToArray();
    }

    public static bool TryUnpack(byte[] payload, out List<ObfuscationAnchor> anchors)
    {
        anchors = [];
        if (payload == null || payload.Length < 8)
        {
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4));
        if (magic != BundleMagic)
        {
            return false;
        }

        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(4, 2));
        int offset = 8;

        for (int i = 0; i < count; i++)
        {
            if (offset + 16 > payload.Length)
            {
                return false;
            }

            var type = (AnchorType)payload[offset];
            long physOffset = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(offset + 4, 8));
            int len = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(offset + 12, 4));
            offset += 16;

            if (offset + len > payload.Length || len < 0)
            {
                return false;
            }

            byte[] data = new byte[len];
            Buffer.BlockCopy(payload, offset, data, 0, len);
            offset += len;

            anchors.Add(new ObfuscationAnchor
            {
                Type = type,
                PhysicalOffset = physOffset,
                Length = len,
                Data = data
            });
        }

        return true;
    }
}
