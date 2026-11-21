using System.Security.Cryptography;

namespace VxLock.Core.Crypto;

public sealed class AesGcmCipher : IVxCipher
{
    public byte[] Encrypt(byte[] key, byte[] nonce, byte[] plaintext, byte[]? associatedData, out byte[] authTag)
    {
        using var aes = new AesGcm(key, 16);
        byte[] ciphertext = new byte[plaintext.Length];
        authTag = new byte[16];

        aes.Encrypt(
            nonce.AsSpan(),
            plaintext.AsSpan(),
            ciphertext.AsSpan(),
            authTag.AsSpan(),
            associatedData.AsSpan()
        );

        return ciphertext;
    }

    public byte[] Decrypt(byte[] key, byte[] nonce, byte[] ciphertext, byte[] authTag, byte[]? associatedData)
    {
        using var aes = new AesGcm(key, 16);
        byte[] plaintext = new byte[ciphertext.Length];

        aes.Decrypt(
            nonce.AsSpan(),
            ciphertext.AsSpan(),
            authTag.AsSpan(),
            plaintext.AsSpan(),
            associatedData.AsSpan()
        );

        return plaintext;
    }
}
