using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using WinTorrent.Network.WireGuard;

namespace WinTorrent.Network.OpenVpn;

static class OpenVpnCrypto
{
    public static HashAlgorithmName? HashName(string auth) => auth.Replace("RSA-", "").Replace("-", "") switch
    {
        "SHA1" => HashAlgorithmName.SHA1,
        "SHA256" => HashAlgorithmName.SHA256,
        "SHA384" => HashAlgorithmName.SHA384,
        "SHA512" => HashAlgorithmName.SHA512,
        "MD5" => HashAlgorithmName.MD5,
        _ => null,
    };

    public static int HashSize(HashAlgorithmName name)
        => name == HashAlgorithmName.MD5 ? 16 : name == HashAlgorithmName.SHA1 ? 20 : name == HashAlgorithmName.SHA256 ? 32 : name == HashAlgorithmName.SHA384 ? 48 : 64;

    /// <summary>The pseudo-random function of TLS 1.0, which OpenVPN uses for its own keys whatever the TLS version.</summary>
    public static byte[] Prf(ReadOnlySpan<byte> secret, string label, int length, params ReadOnlySpan<byte[]> seeds)
    {
        byte[] seed = [.. Encoding.ASCII.GetBytes(label)];
        foreach (var part in seeds)
            seed = [.. seed, .. part];
        var half = (secret.Length + 1) / 2;
        var result = new byte[length];
        Expand(HashAlgorithmName.MD5, secret[..half].ToArray(), seed, result);
        Expand(HashAlgorithmName.SHA1, secret[^half..].ToArray(), seed, result);
        return result;

        static void Expand(HashAlgorithmName hash, byte[] key, byte[] seed, Span<byte> into)
        {
            var a = CryptographicOperations.HmacData(hash, key, seed);
            while (into.Length > 0)
            {
                var block = CryptographicOperations.HmacData(hash, key, (byte[])[.. a, .. seed]);
                var count = Math.Min(block.Length, into.Length);
                for (var i = 0; i < count; i++)
                    into[i] ^= block[i];
                into = into[count..];
                a = CryptographicOperations.HmacData(hash, key, a);
            }
        }
    }
}

/// <summary>Two sets of keys in 256 bytes: for each direction 64 bytes for the cipher and 64 for authentication.</summary>
static class StaticKey
{
    public static ReadOnlySpan<byte> Cipher(byte[] key, int set) => key.AsSpan(set * 128, 64);
    public static ReadOnlySpan<byte> Hmac(byte[] key, int set) => key.AsSpan(set * 128 + 64, 64);

    public static byte[] Parse(string text)
    {
        var hex = string.Concat(text.Split('\n').Select(l => l.Trim()).SkipWhile(l => !l.StartsWith("-----BEGIN")).Skip(1).TakeWhile(l => !l.StartsWith("-----END")));
        try
        {
            if (Convert.FromHexString(hex) is { Length: 256 } key)
                return key;
        }
        catch (FormatException)
        {
        }
        throw new VpnException("BAD_FILE", "The shared key in the file (tls-auth or tls-crypt) is damaged.");
    }

    /// <summary>A version 2 key: 256 bytes for the client, then a blob only the server can open.</summary>
    public static (byte[] Key, byte[] Wrapped) ParseV2(string text)
    {
        var body = string.Concat(text.Split('\n').Select(l => l.Trim()).SkipWhile(l => !l.StartsWith("-----BEGIN")).Skip(1).TakeWhile(l => !l.StartsWith("-----END")));
        try
        {
            if (Convert.FromBase64String(body) is { Length: > 256 and < 2048 } raw)
                return (raw[..256], raw[256..]);
        }
        catch (FormatException)
        {
        }
        throw new VpnException("BAD_FILE", "The key in the file (tls-crypt-v2) is damaged.");
    }
}

/// <summary>Protects control packets with a key shared by all of a provider's customers. TLS inside does the real work.</summary>
sealed class ControlWrap
{
    enum Kind { Plain, Auth, Crypt }

    const int Prefix = 9; // opcode and session id
    readonly Kind kind;
    readonly HashAlgorithmName hash = HashAlgorithmName.SHA256;
    readonly byte[] sendMac = [], receiveMac = [];
    readonly Aes? sendCipher, receiveCipher;
    readonly byte[]? wrappedKey;
    readonly uint startedAt = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    uint counter;

    public ControlWrap(OpenVpnProfile profile)
    {
        if (profile.TlsCryptV2 is not null || profile.TlsCrypt is not null)
        {
            kind = Kind.Crypt;
            byte[] key;
            if (profile.TlsCryptV2 is { } v2)
                (key, wrappedKey) = StaticKey.ParseV2(v2);
            else
                key = StaticKey.Parse(profile.TlsCrypt!);
            (sendMac, receiveMac) = (StaticKey.Hmac(key, 1)[..32].ToArray(), StaticKey.Hmac(key, 0)[..32].ToArray());
            (sendCipher, receiveCipher) = (Aes.Create(), Aes.Create());
            sendCipher.Key = StaticKey.Cipher(key, 1)[..32].ToArray();
            receiveCipher.Key = StaticKey.Cipher(key, 0)[..32].ToArray();
        }
        else if (profile.TlsAuth is { } auth)
        {
            kind = Kind.Auth;
            hash = OpenVpnCrypto.HashName(profile.Auth)!.Value;
            var key = StaticKey.Parse(auth);
            var size = OpenVpnCrypto.HashSize(hash);
            var send = profile.KeyDirection == 1 ? 1 : 0;
            var receive = profile.KeyDirection == 0 ? 1 : 0;
            (sendMac, receiveMac) = (StaticKey.Hmac(key, send)[..size].ToArray(), StaticKey.Hmac(key, receive)[..size].ToArray());
        }
    }

    public bool HasWrappedKey => wrappedKey is not null;

    /// <summary>Takes a control packet of opcode, session id and body, and returns what goes on the wire.</summary>
    public byte[] Wrap(byte[] packet)
    {
        if (kind == Kind.Plain)
            return packet;
        var head = packet.AsSpan(0, Prefix);
        var body = packet.AsSpan(Prefix);
        Span<byte> id = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(id, ++counter);
        BinaryPrimitives.WriteUInt32BigEndian(id[4..], startedAt);
        if (kind == Kind.Auth)
        {
            var mac = CryptographicOperations.HmacData(hash, sendMac, (byte[])[.. id, .. packet]);
            return [.. head, .. mac, .. id, .. body];
        }
        var tag = HMACSHA256.HashData(sendMac, (byte[])[.. head, .. id, .. body]);
        var hidden = body.ToArray();
        Counter(sendCipher!, tag, hidden);
        return [.. head, .. id, .. tag, .. hidden, .. (packet[0] >> 3 == OpenVpnLink.HardResetClientV3 ? wrappedKey! : [])];
    }

    /// <summary>Undoes <see cref="Wrap"/>, or returns null for a packet that was not made with the shared key.</summary>
    public byte[]? Unwrap(ReadOnlySpan<byte> wire)
    {
        if (wire.Length < Prefix)
            return null;
        if (kind == Kind.Plain)
            return wire.ToArray();
        var head = wire[..Prefix];
        var macSize = kind == Kind.Auth ? receiveMac.Length : 32;
        if (wire.Length < Prefix + 8 + macSize)
            return null;
        if (kind == Kind.Auth)
        {
            var rest = wire[(Prefix + macSize)..];
            var expected = CryptographicOperations.HmacData(hash, receiveMac, (byte[])[.. rest[..8], .. head, .. rest[8..]]);
            return CryptographicOperations.FixedTimeEquals(expected, wire.Slice(Prefix, macSize)) ? [.. head, .. rest[8..]] : null;
        }
        var id = wire.Slice(Prefix, 8);
        var tag = wire.Slice(Prefix + 8, 32);
        var body = wire[(Prefix + 40)..].ToArray();
        Counter(receiveCipher!, tag, body);
        return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(receiveMac, (byte[])[.. head, .. id, .. body]), tag) ? [.. head, .. body] : null;
    }

    /// <summary>AES in counter mode, which .NET does not offer by itself. The tag's first half is the starting counter.</summary>
    static void Counter(Aes aes, ReadOnlySpan<byte> tag, Span<byte> data)
    {
        Span<byte> block = stackalloc byte[16], stream = stackalloc byte[16];
        tag[..16].CopyTo(block);
        for (var at = 0; at < data.Length; at += 16)
        {
            aes.EncryptEcb(block, stream, PaddingMode.None);
            for (var i = 0; i < 16 && at + i < data.Length; i++)
                data[at + i] ^= stream[i];
            for (var i = 15; i >= 0 && ++block[i] == 0; i--)
            {
            }
        }
    }
}

/// <summary>The keys for one period of the data channel. Sending is not thread safe; the caller holds a lock.</summary>
sealed class DataKey : IDisposable
{
    /// <summary>The most any cipher adds to a packet: header, id, SHA-512, vector and padding.</summary>
    public const int MaxOverhead = 4 + 4 + 64 + 16 + 16;

    readonly AesGcm? sendGcm, receiveGcm;
    readonly ChaCha20Poly1305? sendChaCha, receiveChaCha;
    readonly Aes? sendCbc, receiveCbc;
    readonly HashAlgorithmName hash;
    readonly byte[] sendMac, receiveMac;
    readonly byte[] sendNonce = new byte[12], receiveNonce = new byte[12];
    readonly ReplayWindow replay = new();
    byte[] scratch = new byte[4096];
    uint counter;

    public DataKey(string cipher, string auth, byte[] keys)
    {
        var sendKey = StaticKey.Cipher(keys, 0);
        var receiveKey = StaticKey.Cipher(keys, 1);
        var size = cipher == "CHACHA20-POLY1305" ? 32 : int.Parse(cipher.Split('-')[1]) / 8;
        hash = OpenVpnCrypto.HashName(auth)!.Value;
        MacSize = OpenVpnCrypto.HashSize(hash);
        (sendMac, receiveMac) = (StaticKey.Hmac(keys, 0)[..MacSize].ToArray(), StaticKey.Hmac(keys, 1)[..MacSize].ToArray());
        StaticKey.Hmac(keys, 0)[..8].CopyTo(sendNonce.AsSpan(4));
        StaticKey.Hmac(keys, 1)[..8].CopyTo(receiveNonce.AsSpan(4));
        if (cipher.EndsWith("GCM"))
            (sendGcm, receiveGcm) = (new AesGcm(sendKey[..size], 16), new AesGcm(receiveKey[..size], 16));
        else if (cipher.StartsWith("CHACHA"))
            (sendChaCha, receiveChaCha) = (new ChaCha20Poly1305(sendKey[..size]), new ChaCha20Poly1305(receiveKey[..size]));
        else
        {
            (sendCbc, receiveCbc) = (Aes.Create(), Aes.Create());
            sendCbc.Key = sendKey[..size].ToArray();
            receiveCbc.Key = receiveKey[..size].ToArray();
        }
    }

    public int MacSize { get; }
    public bool IsCbc => sendCbc is not null;
    public long CreatedAt { get; } = Environment.TickCount64;
    public uint Used => counter;

    /// <summary>Writes a data packet into <paramref name="wire"/>, whose first <paramref name="header"/> bytes are already there.</summary>
    public int Seal(Span<byte> wire, int header, ReadOnlySpan<byte> plain)
    {
        if (counter == uint.MaxValue)
            throw new CryptographicException("The key is used up."); // a repeated number would break the cipher
        Span<byte> id = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(id, ++counter);
        if (sendCbc is not null)
        {
            var clear = scratch.AsSpan(0, 4 + plain.Length);
            id.CopyTo(clear);
            plain.CopyTo(clear[4..]);
            var iv = wire.Slice(header + MacSize, 16);
            RandomNumberGenerator.Fill(iv);
            var length = sendCbc.EncryptCbc(clear, iv, wire[(header + MacSize + 16)..]);
            CryptographicOperations.HmacData(hash, sendMac, wire.Slice(header + MacSize, 16 + length), wire.Slice(header, MacSize));
            return header + MacSize + 16 + length;
        }
        id.CopyTo(sendNonce);
        id.CopyTo(wire[header..]);
        // The older header without a peer id is not covered by the authentication.
        var extra = header == 1 ? wire.Slice(1, 4) : wire[..(header + 4)];
        var tag = wire.Slice(header + 4, 16);
        var sealedBytes = wire.Slice(header + 20, plain.Length);
        if (sendGcm is not null)
            sendGcm.Encrypt(sendNonce, plain, sealedBytes, tag, extra);
        else
            sendChaCha!.Encrypt(sendNonce, plain, sealedBytes, tag, extra);
        return header + 20 + plain.Length;
    }

    /// <summary>Checks and decrypts a packet, or returns -1. Called from the receiving thread only.</summary>
    public int Open(ReadOnlySpan<byte> wire, int header, Span<byte> plain)
    {
        try
        {
            if (receiveCbc is not null)
            {
                if (wire.Length < header + MacSize + 32)
                    return -1;
                Span<byte> mac = stackalloc byte[MacSize];
                CryptographicOperations.HmacData(hash, receiveMac, wire[(header + MacSize)..], mac);
                if (!CryptographicOperations.FixedTimeEquals(mac, wire.Slice(header, MacSize)))
                    return -1;
                var length = receiveCbc.DecryptCbc(wire[(header + MacSize + 16)..], wire.Slice(header + MacSize, 16), plain);
                if (length < 4 || !replay.TryAccept(BinaryPrimitives.ReadUInt32BigEndian(plain)))
                    return -1;
                plain[4..length].CopyTo(plain);
                return length - 4;
            }
            if (wire.Length < header + 20)
                return -1;
            wire.Slice(header, 4).CopyTo(receiveNonce);
            var extra = header == 1 ? wire.Slice(1, 4) : wire[..(header + 4)];
            var body = wire[(header + 20)..];
            if (receiveGcm is not null)
                receiveGcm.Decrypt(receiveNonce, body, wire.Slice(header + 4, 16), plain[..body.Length], extra);
            else
                receiveChaCha!.Decrypt(receiveNonce, body, wire.Slice(header + 4, 16), plain[..body.Length], extra);
            return replay.TryAccept(BinaryPrimitives.ReadUInt32BigEndian(wire[header..])) ? body.Length : -1;
        }
        catch (Exception ex) when (ex is CryptographicException or ObjectDisposedException)
        {
            return -1;
        }
    }

    public void Dispose()
    {
        foreach (var part in (IDisposable?[])[sendGcm, receiveGcm, sendChaCha, receiveChaCha, sendCbc, receiveCbc])
            part?.Dispose();
    }
}
