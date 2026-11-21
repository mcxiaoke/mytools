using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace VxLock.Core.Crypto;

public sealed class ChaCha20Cipher : IVxCipher
{
    public byte[] Encrypt(byte[] key, byte[] nonce, byte[] plaintext, byte[]? associatedData, out byte[] authTag)
    {
        if (ChaCha20Poly1305.IsSupported)
        {
            using var chacha = new ChaCha20Poly1305(key);
            byte[] ciphertext = new byte[plaintext.Length];
            authTag = new byte[16];

            chacha.Encrypt(
                nonce.AsSpan(),
                plaintext.AsSpan(),
                ciphertext.AsSpan(),
                authTag.AsSpan(),
                associatedData.AsSpan()
            );

            return ciphertext;
        }

        // 兼容 Windows 10 等未启用 CNG ChaCha20Poly1305 的环境：RFC 8439 托管实现
        return ManagedEncrypt(key, nonce, plaintext, associatedData, out authTag);
    }

    public byte[] Decrypt(byte[] key, byte[] nonce, byte[] ciphertext, byte[] authTag, byte[]? associatedData)
    {
        if (ChaCha20Poly1305.IsSupported)
        {
            using var chacha = new ChaCha20Poly1305(key);
            byte[] plaintext = new byte[ciphertext.Length];

            chacha.Decrypt(
                nonce.AsSpan(),
                ciphertext.AsSpan(),
                authTag.AsSpan(),
                plaintext.AsSpan(),
                associatedData.AsSpan()
            );

            return plaintext;
        }

        return ManagedDecrypt(key, nonce, ciphertext, authTag, associatedData);
    }

    // ================== RFC 8439 Managed Implementation ==================

    private static byte[] ManagedEncrypt(byte[] key, byte[] nonce, byte[] plaintext, byte[]? aad, out byte[] authTag)
    {
        // 1. 生成 Poly1305 密钥块 (Block 0)
        byte[] polyKeyBlock = ChaCha20Block(key, 0, nonce);
        byte[] r = new byte[16];
        byte[] s = new byte[16];
        Array.Copy(polyKeyBlock, 0, r, 0, 16);
        Array.Copy(polyKeyBlock, 16, s, 0, 16);

        // 2. 加密明文 (从 Counter = 1 开始)
        byte[] ciphertext = ChaCha20Process(key, 1, nonce, plaintext);

        // 3. 计算 Poly1305 AEAD Tag
        authTag = ComputePoly1305Tag(aad, ciphertext, r, s);
        return ciphertext;
    }

    private static byte[] ManagedDecrypt(byte[] key, byte[] nonce, byte[] ciphertext, byte[] expectedTag, byte[]? aad)
    {
        byte[] polyKeyBlock = ChaCha20Block(key, 0, nonce);
        byte[] r = new byte[16];
        byte[] s = new byte[16];
        Array.Copy(polyKeyBlock, 0, r, 0, 16);
        Array.Copy(polyKeyBlock, 16, s, 0, 16);

        byte[] calculatedTag = ComputePoly1305Tag(aad, ciphertext, r, s);
        if (!CryptographicOperations.FixedTimeEquals(calculatedTag, expectedTag))
        {
            throw new CryptographicException("ChaCha20-Poly1305 认证标签校验失败 (密码错误或密文被篡改)。");
        }

        return ChaCha20Process(key, 1, nonce, ciphertext);
    }

    private static byte[] ComputePoly1305Tag(byte[]? aad, byte[] ciphertext, byte[] rBytes, byte[] sBytes)
    {
        aad ??= Array.Empty<byte>();

        int aadPad = (16 - (aad.Length % 16)) % 16;
        int ctPad = (16 - (ciphertext.Length % 16)) % 16;
        int totalLen = aad.Length + aadPad + ciphertext.Length + ctPad + 16;

        byte[] macData = new byte[totalLen];
        int pos = 0;

        Array.Copy(aad, 0, macData, pos, aad.Length);
        pos += aad.Length + aadPad;

        Array.Copy(ciphertext, 0, macData, pos, ciphertext.Length);
        pos += ciphertext.Length + ctPad;

        BinaryPrimitives.WriteUInt64LittleEndian(macData.AsSpan(pos, 8), (ulong)aad.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(macData.AsSpan(pos + 8, 8), (ulong)ciphertext.Length);

        // Clamping r
        byte[] rClamped = (byte[])rBytes.Clone();
        rClamped[3] &= 15; rClamped[7] &= 15; rClamped[11] &= 15; rClamped[15] &= 15;
        rClamped[4] &= 252; rClamped[8] &= 252; rClamped[12] &= 252;

        BigInteger r = ToUnsignedBigInteger(rClamped);
        BigInteger s = ToUnsignedBigInteger(sBytes);
        BigInteger p = (BigInteger.One << 130) - 5;
        BigInteger acc = BigInteger.Zero;

        for (int i = 0; i < macData.Length; i += 16)
        {
            int chunkLen = Math.Min(16, macData.Length - i);
            byte[] chunk = new byte[chunkLen + 2]; // +1 for 0x01, +1 for sign zero
            Array.Copy(macData, i, chunk, 0, chunkLen);
            chunk[chunkLen] = 0x01; // RFC 8439: append 0x01 byte to each block
            chunk[chunkLen + 1] = 0x00; // ensure positive BigInteger

            BigInteger n = new BigInteger(chunk);
            acc = ((acc + n) * r) % p;
        }

        BigInteger tagInt = (acc + s) % (BigInteger.One << 128);
        byte[] tagBytesRaw = tagInt.ToByteArray(); // little-endian
        byte[] tag = new byte[16];
        int copyLen = Math.Min(16, tagBytesRaw.Length);
        Array.Copy(tagBytesRaw, 0, tag, 0, copyLen);
        return tag;
    }

    private static BigInteger ToUnsignedBigInteger(byte[] bytes)
    {
        byte[] unsigned = new byte[bytes.Length + 1];
        Array.Copy(bytes, 0, unsigned, 0, bytes.Length);
        return new BigInteger(unsigned);
    }

    private static byte[] ChaCha20Process(byte[] key, uint startCounter, byte[] nonce, byte[] input)
    {
        byte[] output = new byte[input.Length];
        uint counter = startCounter;
        int offset = 0;

        while (offset < input.Length)
        {
            byte[] block = ChaCha20Block(key, counter, nonce);
            int count = Math.Min(64, input.Length - offset);
            for (int i = 0; i < count; i++)
            {
                output[offset + i] = (byte)(input[offset + i] ^ block[i]);
            }
            offset += count;
            counter++;
        }

        return output;
    }

    private static byte[] ChaCha20Block(byte[] key, uint counter, byte[] nonce)
    {
        uint[] state = new uint[16];
        state[0] = 0x61707865;
        state[1] = 0x3320646e;
        state[2] = 0x79622d32;
        state[3] = 0x6b206574;

        for (int i = 0; i < 8; i++)
            state[4 + i] = BinaryPrimitives.ReadUInt32LittleEndian(key.AsSpan(i * 4, 4));

        state[12] = counter;
        for (int i = 0; i < 3; i++)
            state[13 + i] = BinaryPrimitives.ReadUInt32LittleEndian(nonce.AsSpan(i * 4, 4));

        uint[] working = (uint[])state.Clone();

        for (int i = 0; i < 10; i++)
        {
            QuarterRound(ref working[0], ref working[4], ref working[8], ref working[12]);
            QuarterRound(ref working[1], ref working[5], ref working[9], ref working[13]);
            QuarterRound(ref working[2], ref working[6], ref working[10], ref working[14]);
            QuarterRound(ref working[3], ref working[7], ref working[11], ref working[15]);

            QuarterRound(ref working[0], ref working[5], ref working[10], ref working[15]);
            QuarterRound(ref working[1], ref working[6], ref working[11], ref working[12]);
            QuarterRound(ref working[2], ref working[7], ref working[8], ref working[13]);
            QuarterRound(ref working[3], ref working[4], ref working[9], ref working[14]);
        }

        byte[] output = new byte[64];
        for (int i = 0; i < 16; i++)
        {
            uint val = working[i] + state[i];
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(i * 4, 4), val);
        }

        return output;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void QuarterRound(ref uint a, ref uint b, ref uint c, ref uint d)
    {
        a += b; d = BitOperations.RotateLeft(d ^ a, 16);
        c += d; b = BitOperations.RotateLeft(b ^ c, 12);
        a += b; d = BitOperations.RotateLeft(d ^ a, 8);
        c += d; b = BitOperations.RotateLeft(b ^ c, 7);
    }
}
