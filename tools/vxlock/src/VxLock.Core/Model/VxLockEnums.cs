namespace VxLock.Core.Model;

public enum CipherAlgorithm : ushort
{
    Aes256Gcm = 1,
    ChaCha20Poly1305 = 2
}

public enum CompressionAlgorithm : ushort
{
    None = 0,
    Zlib = 1
}

public enum VhdxStatus
{
    NormalVhdx = 0,
    Locked = 1,
    Corrupted = 2,
    NotFound = 3,
    InUse = 4
}
