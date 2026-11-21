namespace VxLock.Core.Crypto;

public interface IVxCipher
{
    byte[] Encrypt(byte[] key, byte[] nonce, byte[] plaintext, byte[]? associatedData, out byte[] authTag);
    byte[] Decrypt(byte[] key, byte[] nonce, byte[] ciphertext, byte[] authTag, byte[]? associatedData);
}
