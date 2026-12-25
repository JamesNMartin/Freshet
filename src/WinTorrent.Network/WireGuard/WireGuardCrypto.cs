using System.Buffers.Binary;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Math.EC.Rfc7748;

namespace WinTorrent.Network.WireGuard;

/// <summary>The primitives WireGuard is built from: X25519, BLAKE2s, HKDF over HMAC-BLAKE2s and ChaCha20-Poly1305.</summary>
static class WireGuardCrypto
{
    public const int KeySize = 32;
    public const int TagSize = 16;

    public static byte[] GeneratePrivateKey()
    {
        var key = RandomNumberGenerator.GetBytes(KeySize);
        key[0] &= 248;
        key[31] = (byte)((key[31] & 127) | 64);
        return key;
    }

    public static byte[] PublicKey(byte[] privateKey)
    {
        var result = new byte[KeySize];
        X25519.ScalarMultBase(privateKey, 0, result, 0);
        return result;
    }

    /// <summary>Diffie-Hellman; rejects low order points, which would otherwise yield a predictable secret.</summary>
    public static byte[] SharedSecret(byte[] privateKey, byte[] publicKey)
    {
        var result = new byte[KeySize];
        if (!X25519.CalculateAgreement(privateKey, 0, publicKey, 0, result, 0))
            throw new CryptographicException("Invalid WireGuard public key.");
        return result;
    }

    public static byte[] Hash(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b = default)
    {
        var digest = new Blake2sDigest(256);
        digest.BlockUpdate(a);
        digest.BlockUpdate(b);
        var result = new byte[32];
        digest.DoFinal(result, 0);
        return result;
    }

    /// <summary>BLAKE2s in its native keyed mode with a 16 byte output, as used for mac1, mac2 and cookies.</summary>
    public static byte[] Mac(byte[] key, ReadOnlySpan<byte> data)
    {
        var digest = new Blake2sDigest(key, 16, null, null);
        digest.BlockUpdate(data);
        var result = new byte[16];
        digest.DoFinal(result, 0);
        return result;
    }

    static byte[] Hmac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
    {
        Span<byte> inner = stackalloc byte[64];
        Span<byte> outer = stackalloc byte[64];
        key.CopyTo(inner);
        key.CopyTo(outer);
        for (var i = 0; i < 64; i++)
        {
            inner[i] ^= 0x36;
            outer[i] ^= 0x5c;
        }
        return Hash(outer, Hash(inner, data));
    }

    public static byte[] Kdf1(byte[] key, ReadOnlySpan<byte> input) => Hmac(Hmac(key, input), [1]);

    public static (byte[], byte[]) Kdf2(byte[] key, ReadOnlySpan<byte> input)
    {
        var secret = Hmac(key, input);
        var first = Hmac(secret, [1]);
        return (first, Hmac(secret, [.. first, 2]));
    }

    public static (byte[], byte[], byte[]) Kdf3(byte[] key, ReadOnlySpan<byte> input)
    {
        var secret = Hmac(key, input);
        var first = Hmac(secret, [1]);
        var second = Hmac(secret, [.. first, 2]);
        return (first, second, Hmac(secret, [.. second, 3]));
    }

    public static void WriteNonce(Span<byte> nonce, ulong counter)
    {
        nonce[..4].Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], counter);
    }

    public static byte[] Seal(byte[] key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associated)
    {
        using var aead = new ChaCha20Poly1305(key);
        var output = new byte[plaintext.Length + TagSize];
        aead.Encrypt(new byte[12], plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length), associated);
        return output;
    }

    public static byte[] Open(byte[] key, ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> associated)
    {
        using var aead = new ChaCha20Poly1305(key);
        var output = new byte[sealedData.Length - TagSize];
        aead.Decrypt(new byte[12], sealedData[..^TagSize], sealedData[^TagSize..], output, associated);
        return output;
    }

    /// <summary>XChaCha20-Poly1305 decryption, needed only for cookie replies.</summary>
    public static byte[] OpenX(byte[] key, ReadOnlySpan<byte> nonce24, ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> associated)
    {
        using var aead = new ChaCha20Poly1305(HChaCha20(key, nonce24[..16]));
        Span<byte> nonce = stackalloc byte[12];
        nonce[..4].Clear();
        nonce24[16..24].CopyTo(nonce[4..]);
        var output = new byte[sealedData.Length - TagSize];
        aead.Decrypt(nonce, sealedData[..^TagSize], sealedData[^TagSize..], output, associated);
        return output;
    }

    public static byte[] HChaCha20(ReadOnlySpan<byte> key, ReadOnlySpan<byte> nonce16)
    {
        Span<uint> s = stackalloc uint[16];
        s[0] = 0x61707865; s[1] = 0x3320646e; s[2] = 0x79622d32; s[3] = 0x6b206574;
        for (var i = 0; i < 8; i++)
            s[4 + i] = BinaryPrimitives.ReadUInt32LittleEndian(key[(i * 4)..]);
        for (var i = 0; i < 4; i++)
            s[12 + i] = BinaryPrimitives.ReadUInt32LittleEndian(nonce16[(i * 4)..]);
        for (var round = 0; round < 10; round++)
        {
            Quarter(ref s[0], ref s[4], ref s[8], ref s[12]);
            Quarter(ref s[1], ref s[5], ref s[9], ref s[13]);
            Quarter(ref s[2], ref s[6], ref s[10], ref s[14]);
            Quarter(ref s[3], ref s[7], ref s[11], ref s[15]);
            Quarter(ref s[0], ref s[5], ref s[10], ref s[15]);
            Quarter(ref s[1], ref s[6], ref s[11], ref s[12]);
            Quarter(ref s[2], ref s[7], ref s[8], ref s[13]);
            Quarter(ref s[3], ref s[4], ref s[9], ref s[14]);
        }
        var output = new byte[32];
        for (var i = 0; i < 4; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(i * 4), s[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(16 + i * 4), s[12 + i]);
        }
        return output;
    }

    static void Quarter(ref uint a, ref uint b, ref uint c, ref uint d)
    {
        a += b; d = uint.RotateLeft(d ^ a, 16);
        c += d; b = uint.RotateLeft(b ^ c, 12);
        a += b; d = uint.RotateLeft(d ^ a, 8);
        c += d; b = uint.RotateLeft(b ^ c, 7);
    }
}
