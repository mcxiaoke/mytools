using System.Security.Cryptography;
using System.Text;
using VxLock.Core.Model;

namespace VxLock.Core.Crypto;

public static class KeyDerivation
{
    public static byte[] DeriveKey(string pin, byte[] salt, int iterations = 100_000)
    {
        byte[] pinBytes = Encoding.UTF8.GetBytes(pin.Normalize(NormalizationForm.FormC));
        return Rfc2898DeriveBytes.Pbkdf2(
            pinBytes,
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            32 // 256 bits key
        );
    }
}

public static class CipherFactory
{
    public static IVxCipher Create(CipherAlgorithm algo)
    {
        return algo switch
        {
            CipherAlgorithm.Aes256Gcm => new AesGcmCipher(),
            CipherAlgorithm.ChaCha20Poly1305 => new ChaCha20Cipher(),
            _ => throw new NotSupportedException($"不支持的加密算法标识: {algo}")
        };
    }
}
