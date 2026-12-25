using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using static WinTorrent.Network.WireGuard.WireGuardCrypto;

namespace WinTorrent.Network.WireGuard;

sealed record HandshakeResult(uint LocalIndex, uint RemoteIndex, byte[] SendKey, byte[] ReceiveKey, bool Initiator);

/// <summary>The Noise_IKpsk2 handshake exactly as WireGuard frames it, from both sides.</summary>
sealed class Noise
{
    public const int InitiationSize = 148;
    public const int ResponseSize = 92;
    public const int CookieReplySize = 64;
    public const int TransportHeaderSize = 16;

    static readonly byte[] InitialChain = Hash(Encoding.ASCII.GetBytes("Noise_IKpsk2_25519_ChaChaPoly_BLAKE2s"));
    static readonly byte[] InitialHash = Hash(InitialChain, Encoding.ASCII.GetBytes("WireGuard v1 zx2c4 Jason@zx2c4.com"));

    readonly byte[] localPrivate;
    readonly byte[] localPublic;
    readonly byte[] remotePublic;
    readonly byte[] presharedKey;
    readonly byte[] staticSecret;
    readonly byte[] macKeyOut;
    readonly byte[] macKeyIn;
    readonly byte[] cookieKey;

    // State of the handshake we most recently initiated.
    byte[]? chain, hash, ephemeral;
    uint pendingIndex;
    byte[] lastMac1 = new byte[16];
    byte[]? cookie;
    long cookieReceivedAt;
    byte[] newestTimestamp = new byte[12];
    long lastTimestampNanos;

    public Noise(byte[] privateKey, byte[] peerPublicKey, byte[]? presharedKey)
    {
        localPrivate = privateKey;
        localPublic = PublicKey(privateKey);
        remotePublic = peerPublicKey;
        this.presharedKey = presharedKey ?? new byte[KeySize];
        staticSecret = SharedSecret(localPrivate, remotePublic);
        macKeyOut = Hash("mac1----"u8, remotePublic);
        macKeyIn = Hash("mac1----"u8, localPublic);
        cookieKey = Hash("cookie--"u8, remotePublic);
    }

    public byte[] CreateInitiation()
    {
        pendingIndex = BinaryPrimitives.ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
        ephemeral = GeneratePrivateKey();
        var ephemeralPublic = PublicKey(ephemeral);

        var message = new byte[InitiationSize];
        message[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(4), pendingIndex);
        ephemeralPublic.CopyTo(message, 8);

        hash = Hash(InitialHash, remotePublic);
        chain = Kdf1(InitialChain, ephemeralPublic);
        hash = Hash(hash, ephemeralPublic);
        (chain, var key) = Kdf2(chain, SharedSecret(ephemeral, remotePublic));
        var sealedStatic = Seal(key, localPublic, hash);
        sealedStatic.CopyTo(message, 40);
        hash = Hash(hash, sealedStatic);
        (chain, key) = Kdf2(chain, staticSecret);
        var sealedTime = Seal(key, Timestamp(), hash);
        sealedTime.CopyTo(message, 88);
        hash = Hash(hash, sealedTime);

        AppendMacs(message);
        return message;
    }

    public HandshakeResult? ConsumeResponse(ReadOnlySpan<byte> message)
    {
        if (message.Length != ResponseSize || ephemeral is null || chain is null || hash is null)
            return null;
        if (BinaryPrimitives.ReadUInt32LittleEndian(message[8..]) != pendingIndex || !Mac1Valid(message))
            return null;
        try
        {
            var remoteEphemeral = message.Slice(12, 32).ToArray();
            var h = Hash(hash, remoteEphemeral);
            var c = Kdf1(chain, remoteEphemeral);
            c = Kdf1(c, SharedSecret(ephemeral, remoteEphemeral));
            c = Kdf1(c, SharedSecret(localPrivate, remoteEphemeral));
            (c, var tau, var key) = Kdf3(c, presharedKey);
            h = Hash(h, tau);
            Open(key, message.Slice(44, 16), h);
            var (send, receive) = Kdf2(c, []);
            var result = new HandshakeResult(pendingIndex, BinaryPrimitives.ReadUInt32LittleEndian(message[4..]), send, receive, true);
            ephemeral = chain = hash = null;
            return result;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>Handles a handshake started by the peer, returning the reply to send along with the new keys.</summary>
    public (byte[] Response, HandshakeResult Keys)? ConsumeInitiation(ReadOnlySpan<byte> message)
    {
        if (message.Length != InitiationSize || !Mac1Valid(message))
            return null;
        try
        {
            var remoteIndex = BinaryPrimitives.ReadUInt32LittleEndian(message[4..]);
            var remoteEphemeral = message.Slice(8, 32).ToArray();
            var h = Hash(InitialHash, localPublic);
            var c = Kdf1(InitialChain, remoteEphemeral);
            h = Hash(h, remoteEphemeral);
            (c, var key) = Kdf2(c, SharedSecret(localPrivate, remoteEphemeral));
            var claimed = Open(key, message.Slice(40, 48), h);
            if (!CryptographicOperations.FixedTimeEquals(claimed, remotePublic))
                return null;
            h = Hash(h, message.Slice(40, 48));
            (c, key) = Kdf2(c, staticSecret);
            var timestamp = Open(key, message.Slice(88, 28), h);
            if (timestamp.AsSpan().SequenceCompareTo(newestTimestamp) <= 0)
                return null; // replayed
            newestTimestamp = timestamp;
            h = Hash(h, message.Slice(88, 28));

            var localIndex = BinaryPrimitives.ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
            var replyEphemeral = GeneratePrivateKey();
            var replyPublic = PublicKey(replyEphemeral);
            var response = new byte[ResponseSize];
            response[0] = 2;
            BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(4), localIndex);
            BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(8), remoteIndex);
            replyPublic.CopyTo(response, 12);

            h = Hash(h, replyPublic);
            c = Kdf1(c, replyPublic);
            c = Kdf1(c, SharedSecret(replyEphemeral, remoteEphemeral));
            c = Kdf1(c, SharedSecret(replyEphemeral, remotePublic));
            (c, var tau, key) = Kdf3(c, presharedKey);
            h = Hash(h, tau);
            Seal(key, [], h).CopyTo(response, 44);
            AppendMacs(response);

            var (receive, send) = Kdf2(c, []);
            return (response, new HandshakeResult(localIndex, remoteIndex, send, receive, false));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public void ConsumeCookieReply(ReadOnlySpan<byte> message)
    {
        if (message.Length != CookieReplySize || BinaryPrimitives.ReadUInt32LittleEndian(message[4..]) != pendingIndex)
            return;
        try
        {
            cookie = OpenX(cookieKey, message.Slice(8, 24), message.Slice(32, 32), lastMac1);
            cookieReceivedAt = Environment.TickCount64;
        }
        catch (CryptographicException)
        {
            // Not from our peer.
        }
    }

    bool Mac1Valid(ReadOnlySpan<byte> message)
        => CryptographicOperations.FixedTimeEquals(Mac(macKeyIn, message[..^32]), message[^32..^16]);

    void AppendMacs(byte[] message)
    {
        lastMac1 = Mac(macKeyOut, message.AsSpan(0, message.Length - 32));
        lastMac1.CopyTo(message, message.Length - 32);
        if (cookie is not null && Environment.TickCount64 - cookieReceivedAt < 120_000)
            Mac(cookie, message.AsSpan(0, message.Length - 16)).CopyTo(message, message.Length - 16);
    }

    /// <summary>TAI64N, kept strictly increasing because the peer drops anything older than it has seen.</summary>
    byte[] Timestamp()
    {
        var nanos = Math.Max((DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100, lastTimestampNanos + 1);
        lastTimestampNanos = nanos;
        var result = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(result, 0x400000000000000aUL + (ulong)(nanos / 1_000_000_000));
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(8), (uint)(nanos % 1_000_000_000));
        return result;
    }
}
