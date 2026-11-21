using System.Buffers.Binary;
using System.Text;

namespace VxLock.Core.Analysis;

public sealed class NtfsLayoutInfo
{
    public bool IsNtfs { get; set; }
    public long PartitionPhysicalOffset { get; set; }
    public long MftPhysicalOffset { get; set; }
    public int MftSizeToLock { get; set; } = 2 * 1024 * 1024; // 默认混淆 2 MB (2048 个 MFT Records)
    public long BackupVbrPhysicalOffset { get; set; } = -1;
    public int VbrSize { get; set; } = 512;
    public string Diagnostics { get; set; } = string.Empty;

    public override string ToString() =>
        IsNtfs
            ? $"NTFS Partition @ 0x{PartitionPhysicalOffset:X8} ({PartitionPhysicalOffset / 1024.0 / 1024.0:F1} MB), $MFT @ 0x{MftPhysicalOffset:X8} ({MftPhysicalOffset / 1024.0 / 1024.0:F2} MB, {MftSizeToLock / 1024 / 1024}MB), Backup VBR @ {(BackupVbrPhysicalOffset > 0 ? $"0x{BackupVbrPhysicalOffset:X8} ({BackupVbrPhysicalOffset / 1024.0 / 1024.0:F2} MB)" : "N/A (Sparse Unallocated)")}"
            : $"Non-NTFS or unsupported volume layout ({Diagnostics})";
}

public static class NtfsLayoutDetector
{
    private static readonly byte[] BasicDataGuidBytes =
    [
        0xA2, 0xA0, 0xD0, 0xEB, 0xE5, 0xB9, 0x33, 0x44, 0x87, 0xC0, 0x68, 0xB6, 0xB7, 0x26, 0x99, 0xC7
    ];

    public static NtfsLayoutInfo Detect(Stream stream, int mftSizeMb = 2)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var result = new NtfsLayoutInfo
        {
            MftSizeToLock = Math.Max(1, Math.Min(16, mftSizeMb)) * 1024 * 1024
        };

        if (stream.Length < 16 * 1024 * 1024)
        {
            result.Diagnostics = "File size is smaller than 16 MB";
            return result;
        }

        // 1. 尝试检测 GPT (物理 4MB 处的 LBA 1)
        long gptPhysOffset = TranslateVirtualToPhysical(stream, 512); // LBA 1
        if (gptPhysOffset < 0) gptPhysOffset = 4 * 1024 * 1024 + 512;

        ulong startLba = 0;
        ulong endLba = 0;
        bool foundPartition = false;

        if (gptPhysOffset + 512 <= stream.Length)
        {
            byte[] gptSector = new byte[512];
            stream.Seek(gptPhysOffset, SeekOrigin.Begin);
            if (stream.Read(gptSector, 0, 512) == 512 && Encoding.ASCII.GetString(gptSector, 0, 8) == "EFI PART")
            {
                uint numPartEntries = BinaryPrimitives.ReadUInt32LittleEndian(gptSector.AsSpan(80, 4));
                uint partEntrySize = BinaryPrimitives.ReadUInt32LittleEndian(gptSector.AsSpan(84, 4));
                if (numPartEntries > 0 && partEntrySize >= 128)
                {
                    long gptEntriesPhys = TranslateVirtualToPhysical(stream, 1024); // LBA 2
                    if (gptEntriesPhys < 0) gptEntriesPhys = 4 * 1024 * 1024 + 1024;

                    if (gptEntriesPhys + (numPartEntries * partEntrySize) <= stream.Length)
                    {
                        stream.Seek(gptEntriesPhys, SeekOrigin.Begin);
                        int entriesToRead = (int)Math.Min(numPartEntries, 32);
                        byte[] entriesBuf = new byte[entriesToRead * (int)partEntrySize];
                        stream.ReadExactly(entriesBuf);

                        for (int i = 0; i < entriesToRead; i++)
                        {
                            int entryOffset = i * (int)partEntrySize;
                            ReadOnlySpan<byte> typeGuid = entriesBuf.AsSpan(entryOffset, 16);
                            if (typeGuid.SequenceEqual(BasicDataGuidBytes))
                            {
                                startLba = BinaryPrimitives.ReadUInt64LittleEndian(entriesBuf.AsSpan(entryOffset + 32, 8));
                                endLba = BinaryPrimitives.ReadUInt64LittleEndian(entriesBuf.AsSpan(entryOffset + 40, 8));
                                foundPartition = true;
                                break;
                            }
                        }
                    }
                }
            }
        }

        // 2. 若未检测到 GPT，尝试检测 MBR (LBA 0)
        if (!foundPartition)
        {
            long mbrPhys = TranslateVirtualToPhysical(stream, 0); // LBA 0
            if (mbrPhys < 0) mbrPhys = 4 * 1024 * 1024;

            if (mbrPhys + 512 <= stream.Length)
            {
                byte[] mbrSector = new byte[512];
                stream.Seek(mbrPhys, SeekOrigin.Begin);
                if (stream.Read(mbrSector, 0, 512) == 512 && mbrSector[510] == 0x55 && mbrSector[511] == 0xAA)
                {
                    for (int i = 0; i < 4; i++)
                    {
                        int pOff = 0x1BE + (i * 16);
                        byte partType = mbrSector[pOff + 4];
                        if (partType == 0x07) // NTFS
                        {
                            uint startSec = BinaryPrimitives.ReadUInt32LittleEndian(mbrSector.AsSpan(pOff + 8, 4));
                            uint countSec = BinaryPrimitives.ReadUInt32LittleEndian(mbrSector.AsSpan(pOff + 12, 4));
                            startLba = startSec;
                            endLba = startSec + countSec - 1;
                            foundPartition = true;
                            break;
                        }
                    }
                }
            }
        }

        // 3. 计算分区的物理绝对偏移 (通过 BAT 虚拟转换)
        long partVirtualOffset = (long)startLba * 512;
        long partPhysOffset = TranslateVirtualToPhysical(stream, partVirtualOffset);
        if (partPhysOffset < 0)
        {
            partPhysOffset = 4 * 1024 * 1024 + partVirtualOffset;
        }

        // 4. 验证 NTFS VBR
        if (partPhysOffset < 0 || partPhysOffset + 512 > stream.Length)
        {
            result.Diagnostics = "Partition offset out of stream bounds";
            return result;
        }

        byte[] vbr = new byte[512];
        stream.Seek(partPhysOffset, SeekOrigin.Begin);
        if (stream.Read(vbr, 0, 512) != 512)
        {
            result.Diagnostics = "Failed to read VBR sector";
            return result;
        }

        string oemId = Encoding.ASCII.GetString(vbr, 3, 8);
        if (oemId != "NTFS    ")
        {
            result.Diagnostics = $"Not an NTFS filesystem (OEM ID: '{oemId}')";
            return result;
        }

        // 解析 BPB
        ushort bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(vbr.AsSpan(11, 2));
        byte sectorsPerCluster = vbr[13];
        long totalSectors = BinaryPrimitives.ReadInt64LittleEndian(vbr.AsSpan(40, 8));
        long mftStartLcn = BinaryPrimitives.ReadInt64LittleEndian(vbr.AsSpan(48, 8));

        if (bytesPerSector == 0 || sectorsPerCluster == 0 || mftStartLcn <= 0)
        {
            result.Diagnostics = "Invalid NTFS BPB parameters";
            return result;
        }

        long clusterSize = (long)bytesPerSector * sectorsPerCluster;

        // 5. 计算 $MFT 虚拟偏移并换算为物理文件偏移 (支持 Dynamic/Sparse 磁盘)
        long mftVirtualOffset = partVirtualOffset + (mftStartLcn * clusterSize);
        long mftPhysOffset = TranslateVirtualToPhysical(stream, mftVirtualOffset);

        if (mftPhysOffset < 0 || mftPhysOffset + 1024 > stream.Length)
        {
            result.Diagnostics = $"$MFT physical offset 0x{mftPhysOffset:X8} out of stream bounds";
            return result;
        }

        // 验证 $MFT 起始位置的前 4 字节是否为 "FILE"
        byte[] mftSig = new byte[4];
        stream.Seek(mftPhysOffset, SeekOrigin.Begin);
        if (stream.Read(mftSig, 0, 4) != 4 || Encoding.ASCII.GetString(mftSig) != "FILE")
        {
            result.Diagnostics = $"$MFT signature mismatch at 0x{mftPhysOffset:X8} (expected 'FILE')";
            return result;
        }

        // 6. 计算 Backup VBR 物理偏移 (支持 Dynamic/Sparse 磁盘)
        long backupVbrVirtualOffset = endLba > 0
            ? (long)endLba * 512
            : partVirtualOffset + ((totalSectors - 1) * bytesPerSector);

        long backupVbrOffset = TranslateVirtualToPhysical(stream, backupVbrVirtualOffset);
        if (backupVbrOffset < 0 || backupVbrOffset + 512 > stream.Length || backupVbrOffset <= partPhysOffset)
        {
            backupVbrOffset = -1; // Sparse 磁盘卷尾未分配，安全置 -1
        }

        result.IsNtfs = true;
        result.PartitionPhysicalOffset = partPhysOffset;
        result.MftPhysicalOffset = mftPhysOffset;
        result.BackupVbrPhysicalOffset = backupVbrOffset;
        result.VbrSize = bytesPerSector;

        return result;
    }

    /// <summary>
    /// 通过 VHDX BAT (Block Allocation Table) 实现虚拟地址到物理文件偏移的精准映射换算。
    /// 天然支持 Fixed 固定磁盘与 Dynamic / Sparse 动态稀疏扩展磁盘。
    /// </summary>
    public static long TranslateVirtualToPhysical(Stream stream, long virtualOffset, uint blockSize = 32 * 1024 * 1024, long batOffset = 0x00300000)
    {
        if (virtualOffset < 0) return -1;

        long blockIndex = virtualOffset / blockSize;
        long blockOffset = virtualOffset % blockSize;
        long batEntryPos = batOffset + (blockIndex * 8);

        if (batEntryPos + 8 <= stream.Length)
        {
            Span<byte> entryBytes = stackalloc byte[8];
            stream.Seek(batEntryPos, SeekOrigin.Begin);
            if (stream.Read(entryBytes) == 8)
            {
                ulong batEntry = BinaryPrimitives.ReadUInt64LittleEndian(entryBytes);
                ulong state = batEntry & 0x7;
                ulong fileOffsetMb = batEntry >> 20;

                // 6 = PAYLOAD_BLOCK_FULLY_PRESENT
                if (state == 6)
                {
                    long phys = ((long)fileOffsetMb * 1024 * 1024) + blockOffset;
                    if (phys >= 0 && phys < stream.Length)
                    {
                        return phys;
                    }
                }
            }
        }

        // 后备线性映射（针对 4MB 起始紧凑连续卷）
        long linearPhys = 4 * 1024 * 1024 + virtualOffset;
        if (linearPhys >= 0 && linearPhys < stream.Length)
        {
            return linearPhys;
        }

        return -1;
    }
}
