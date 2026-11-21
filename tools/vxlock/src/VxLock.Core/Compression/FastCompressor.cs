using System.IO.Compression;

namespace VxLock.Core.Compression;

public static class FastCompressor
{
    public static byte[] CompressZlib(byte[] data, CompressionLevel level = CompressionLevel.Fastest)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, level, leaveOpen: true))
        {
            zlib.Write(data, 0, data.Length);
        }
        return ms.ToArray();
    }

    public static byte[] DecompressZlib(byte[] compressedData)
    {
        using var input = new MemoryStream(compressedData);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return output.ToArray();
    }
}
