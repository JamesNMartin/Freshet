using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace WinTorrent.Network.OpenVpn;

/// <summary>An OpenVPN client over one ordinary socket, for "tun" connections with TLS. Compatible with OpenVPN 2.4 and later servers.</summary>
sealed class OpenVpnLink : ITunnelLink
{
    internal const byte SoftReset = 3, Control = 4, Acknowledge = 5, DataV1 = 6, HardResetClient = 7, HardResetServer = 8, DataV2 = 9, HardResetClientV3 = 10;
    const long OldKeyLife = 60_000;

    static readonly byte[] PingMessage = [0x2a, 0x18, 0x7b, 0xf3, 0x64, 0x1e, 0xb4, 0xcb, 0x07, 0xed, 0x2d, 0x0a, 0x98, 0x1f, 0xc7, 0x48];
    static readonly byte[] ExitMessage = [0x28, 0x7f, 0x34, 0x6b, 0xd4, 0xef, 0x7a, 0x81, 0x2d, 0x56, 0xb8, 0xd3, 0xaf, 0xc5, 0x45, 0x9c, 6];

    readonly OpenVpnProfile profile;
    readonly IPEndPoint endpoint;
    readonly bool tcp;
    readonly string? user;
    readonly ControlWrap wrap;
    readonly Socket socket;
    readonly byte[] session = RandomNumberGenerator.GetBytes(8);
    readonly Lock gate = new();
    readonly SemaphoreSlim tlsWrite = new(1, 1);
    readonly CancellationTokenSource stop = new();
    readonly TaskCompletionSource answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<PushReply> pushed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly StringBuilder pushText = new();
    readonly ControlStream?[] controls = new ControlStream?[8];
    readonly DataKey?[] keys = new DataKey?[8];
    readonly byte[] plainOut = new byte[4096], wireOut = new byte[4096];
    readonly X509Certificate2? clientCertificate;

    string? password;
    byte[]? serverSession;
    Framer framer;
    string? cipher;
    byte[]? firstKeys;
    int activeKey = -1, latestKey, peerId = -1;
    int ping, pingRestart;
    long lastReceived, lastSent, unansweredSince;
    bool renewing, disposed, dead;

    public OpenVpnLink(OpenVpnProfile profile, IPEndPoint endpoint, bool tcp, string? user, string? password)
    {
        this.profile = profile;
        this.endpoint = endpoint;
        this.tcp = tcp;
        this.user = user;
        this.password = password;
        wrap = new ControlWrap(profile);
        framer = new Framer(profile.Framing, profile.Fragment > 0);
        clientCertificate = LoadCertificate(profile);
        socket = new Socket(endpoint.AddressFamily, tcp ? SocketType.Stream : SocketType.Dgram, tcp ? ProtocolType.Tcp : ProtocolType.Udp)
        {
            ReceiveBufferSize = 8 << 20,
            SendBufferSize = 4 << 20,
        };
        if (tcp)
            socket.NoDelay = true;
        else
            socket.IOControl(unchecked((int)0x9800000C), [0], null); // an unreachable reply must not break the socket
    }

    public PacketHandler? PacketReceived { get; set; }
    public long BytesSent { get; private set; }
    public long BytesReceived { get; private set; }
    public long? LastHandshakeAt { get; private set; }

    public bool IsAlive
    {
        get
        {
            var now = Environment.TickCount64;
            lock (gate)
                return !disposed && !dead && activeKey >= 0
                    && (pingRestart <= 0 || now - lastReceived < pingRestart * 1000L)
                    && (unansweredSince == 0 || now - unansweredSince < 60_000);
        }
    }

    static X509Certificate2? LoadCertificate(OpenVpnProfile profile)
    {
        if (profile.Certificate is null)
            return null;
        try
        {
            // Windows cannot use a key that exists only in memory for TLS, so it goes through a PKCS #12 blob.
            using var pem = X509Certificate2.CreateFromPem(profile.Certificate, profile.Key);
            return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw new VpnException("BAD_FILE", "The certificate or key in the file cannot be read.");
        }
    }

    // ---- Connecting -------------------------------------------------------------------------------------------

    public async Task<TunnelAddresses?> OpenAsync(CancellationToken token)
    {
        using var both = CancellationTokenSource.CreateLinkedTokenSource(token, stop.Token);
        await socket.ConnectAsync(endpoint, both.Token).ConfigureAwait(false);
        lastReceived = Environment.TickCount64;
        _ = Task.Factory.StartNew(ReceiveLoop, TaskCreationOptions.LongRunning);
        _ = TimerLoopAsync();

        var control = controls[0] = new ControlStream(0, SendControl);
        await control.SendAsync(wrap.HasWrappedKey ? HardResetClientV3 : HardResetClient, [], both.Token).ConfigureAwait(false);
        await answered.Task.WaitAsync(both.Token).ConfigureAwait(false);
        var tls = await NegotiateAsync(control, 0, both.Token).ConfigureAwait(false);
        _ = ReadMessagesAsync(tls);
        while (true)
        {
            await WriteTlsAsync(tls, "PUSH_REQUEST\0"u8.ToArray(), both.Token).ConfigureAwait(false);
            if (await Task.WhenAny(pushed.Task, Task.Delay(3000, both.Token)).ConfigureAwait(false) == pushed.Task)
                break;
            both.Token.ThrowIfCancellationRequested();
        }
        return Configure(await pushed.Task.ConfigureAwait(false));
    }

    /// <summary>Runs TLS over a control stream and agrees on data keys inside it.</summary>
    async Task<SslStream> NegotiateAsync(ControlStream control, byte keyId, CancellationToken token)
    {
        string? problem = null;
        var tls = new SslStream(control, false);
        var options = new SslClientAuthenticationOptions
        {
            TargetHost = "",
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            AllowTlsResume = false,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            CertificateChainPolicy = ServerCheck.Policy(profile),
            RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                (problem = ServerCheck.Problem(profile, certificate as X509Certificate2, chain, errors)) is null,
        };
        if (clientCertificate is not null)
        {
            options.ClientCertificates = [clientCertificate];
            options.LocalCertificateSelectionCallback = (_, _, _, _, _) => clientCertificate;
        }
        try
        {
            await tls.AuthenticateAsClientAsync(options, token).ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            throw problem is null
                ? new VpnException("TLS", $"A secure connection to the VPN server could not be made: {(ex.InnerException ?? ex).Message}")
                : new VpnException("UNTRUSTED", $"The VPN server cannot be trusted: {problem}.");
        }

        var secret = RandomNumberGenerator.GetBytes(48);
        var (random1, random2) = (RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
        var fallback = profile.FallbackCipher ?? profile.Ciphers[0];
        var described = $"V4,dev-type tun,link-mtu 1559,tun-mtu {profile.TunMtu},proto {(tcp ? "TCPv4_CLIENT" : "UDPv4")},"
            + (profile.FramingDeclared ? "comp-lzo," : "") + (profile.Fragment > 0 ? "mtu-dynamic," : "")
            + $"cipher {fallback},auth {profile.Auth},keysize {(fallback.Contains("128") ? 128 : fallback.Contains("192") ? 192 : 256)},key-method 2,tls-client";
        var about = "IV_VER=2.6.0\nIV_PLAT=win\nIV_PROTO=2\nIV_NCP=2\n" + $"IV_CIPHERS={string.Join(':', profile.Ciphers)}\n"
            + "IV_LZO_STUB=1\nIV_COMP_STUB=1\nIV_COMP_STUBv2=1\nIV_GUI_VER=WinTorrent\n";
        string? name, pass;
        lock (gate)
            (name, pass) = profile.NeedsLogin ? (user ?? "", password ?? "") : (null, null);
        byte[] hello = [0, 0, 0, 0, 2, .. secret, .. random1, .. random2, .. Text(described), .. Text(name), .. Text(pass), .. Text(about)];
        await WriteTlsAsync(tls, hello, token).ConfigureAwait(false);

        var reply = new byte[16384];
        var length = 0;
        while (length < 71 || length < 71 + BinaryPrimitives.ReadUInt16BigEndian(reply.AsSpan(69)))
        {
            var read = length < reply.Length ? await tls.ReadAsync(reply.AsMemory(length), token).ConfigureAwait(false) : 0;
            if (read == 0)
                throw new VpnException("CLOSED", "The VPN server ended the connection while signing in.");
            length += read;
        }
        if (reply[4] != 2)
            throw new VpnException("PROTOCOL", "The VPN server uses a version of OpenVPN that is too old.");
        var master = OpenVpnCrypto.Prf(secret, "OpenVPN master secret", 48, random1, reply[5..37]);
        var expanded = OpenVpnCrypto.Prf(master, "OpenVPN key expansion", 256, random2, reply[37..69], session, serverSession!);
        CryptographicOperations.ZeroMemory(secret);
        CryptographicOperations.ZeroMemory(master);
        lock (gate)
        {
            if (cipher is null)
                firstKeys = expanded; // the server names the cipher in its next message
            else
                Install(keyId, expanded);
        }
        return tls;
    }

    static byte[] Text(string? value)
    {
        if (value is null)
            return [0, 0];
        var bytes = Encoding.UTF8.GetBytes(value);
        return [(byte)((bytes.Length + 1) >> 8), (byte)(bytes.Length + 1), .. bytes, 0];
    }

    async Task WriteTlsAsync(SslStream tls, byte[] data, CancellationToken token)
    {
        await tlsWrite.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await tls.WriteAsync(data, token).ConfigureAwait(false);
        }
        finally
        {
            tlsWrite.Release();
        }
    }

    void Install(byte keyId, byte[] material)
    {
        keys[keyId]?.Dispose();
        keys[keyId] = new DataKey(cipher!, profile.Auth, material);
        CryptographicOperations.ZeroMemory(material);
        (activeKey, renewing) = (keyId, false);
        LastHandshakeAt = Environment.TickCount64;
    }

    /// <summary>What the server decided for this connection.</summary>
    internal sealed record PushReply(IPAddress? IPv4, IPAddress? IPv6, IPAddress[] Dns, string? Cipher, int PeerId, int? Ping, int? PingRestart, int? Mtu, Framing? Framing, string? Token);

    internal static PushReply ParsePush(string text)
    {
        IPAddress? v4 = null, v6 = null;
        var dns = new List<IPAddress>();
        string? cipher = null, authToken = null;
        int? ping = null, restart = null, mtu = null;
        var peer = -1;
        Framing? framing = null;
        foreach (var option in text.Split(','))
        {
            var w = OpenVpnProfile.Words(option);
            if (w.Count < 1)
                continue;
            var first = w.Count > 1 ? w[1] : "";
            int? number = int.TryParse(first, out var n) ? n : null;
            switch (w[0])
            {
                case "ifconfig" when IPAddress.TryParse(first, out var address):
                    v4 = address;
                    break;
                case "ifconfig-ipv6" when IPAddress.TryParse(first.Split('/')[0], out var address):
                    v6 = address;
                    break;
                case "dhcp-option" when w.Count > 2 && first is "DNS" or "DNS6" && IPAddress.TryParse(w[^1], out var server):
                    dns.Add(server);
                    break;
                case "dns" when w.Count > 4 && first == "server" && w[3] == "address":
                    dns.AddRange(w.Skip(4).Select(a => IPAddress.TryParse(a, out var server) ? server : null).OfType<IPAddress>());
                    break;
                case "cipher":
                    cipher = first.ToUpperInvariant();
                    break;
                case "peer-id":
                    peer = number ?? -1;
                    break;
                case "ping":
                    ping = number;
                    break;
                case "ping-restart":
                    restart = number;
                    break;
                case "tun-mtu":
                    mtu = number;
                    break;
                case "comp-lzo" or "compress":
                    framing = OpenVpnProfile.FramingFor(w[0], first);
                    break;
                case "auth-token":
                    authToken = first;
                    break;
            }
        }
        return new PushReply(v4, v6, [.. dns], cipher, peer, ping, restart, mtu, framing, authToken);
    }

    TunnelAddresses Configure(PushReply reply)
    {
        var chosen = reply.Cipher ?? profile.FallbackCipher ?? throw new VpnException("CIPHER", "The VPN server did not choose a cipher, and the file does not name one.");
        if (!OpenVpnProfile.KnownCiphers.Contains(chosen))
            throw new VpnException("CIPHER", $"The VPN server wants the cipher {chosen}, which is outdated and not supported.");
        if (reply.IPv4 is null && reply.IPv6 is null)
            throw new VpnException("NO_ADDRESS", "The VPN server did not hand out an address.");
        int overhead;
        lock (gate)
        {
            cipher = chosen;
            peerId = reply.PeerId;
            if (reply.Framing is { } framing)
                framer = new Framer(framing, profile.Fragment > 0);
            if (reply.Token is { Length: > 0 } authToken)
                password = authToken; // later sign-ins on this connection use it, as the real password may only work once
            ping = Math.Clamp(reply.Ping ?? (profile.Ping > 0 ? profile.Ping : 10), 1, 60);
            pingRestart = reply.PingRestart ?? profile.PingRestart;
            lastReceived = Environment.TickCount64;
            Install(0, firstKeys!);
            firstKeys = null;
            var key = keys[0]!;
            overhead = 4 + Framer.MaxOverhead + (key.IsCbc ? key.MacSize + 16 + 4 + 16 : 20);
        }
        // Whole packets have to fit into an ordinary 1500 byte packet on the outside.
        var limit = (profile.Fragment > 0 ? Math.Min(profile.Fragment, 1500) : 1500) - (endpoint.AddressFamily == AddressFamily.InterNetwork ? 28 : 48) - overhead;
        var mtu = Math.Min(Math.Min(1380, limit), reply.Mtu ?? profile.TunMtu);
        // Without a name server from the provider, a public one is asked, through the tunnel like everything else.
        var dns = reply.Dns.Length > 0 ? reply.Dns : VpnDns.Public;
        return new TunnelAddresses(reply.IPv4, reply.IPv6, dns, mtu);
    }

    // ---- Messages from the server -----------------------------------------------------------------------------

    async Task ReadMessagesAsync(SslStream tls)
    {
        var text = new StringBuilder();
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                var read = await tls.ReadAsync(buffer, stop.Token).ConfigureAwait(false);
                if (read == 0)
                    return;
                foreach (var b in buffer.AsSpan(0, read))
                {
                    if (b != 0)
                    {
                        if (text.Length < 1 << 16)
                            text.Append((char)b);
                        continue;
                    }
                    HandleMessage(text.ToString().Trim());
                    text.Clear();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            pushed.TrySetException(new VpnException("CLOSED", "The VPN server ended the connection."));
        }
    }

    void HandleMessage(string message)
    {
        if (message.StartsWith("PUSH_REPLY"))
        {
            // Long replies arrive in parts: "push-continuation 2" announces another one.
            pushText.Append(message["PUSH_REPLY".Length..]);
            if (!message.Contains("push-continuation 2"))
                pushed.TrySetResult(ParsePush(pushText.ToString()));
        }
        else if (message.StartsWith("AUTH_FAILED"))
        {
            var reason = message.Length > 12 ? message[12..] : "";
            var temporary = reason.StartsWith("TEMP") || reason.StartsWith("SESSION");
            Die(new VpnException(temporary ? "BUSY" : VpnException.SignInRejected, reason.Length == 0 || reason.StartsWith("SESSION")
                ? "The VPN server rejected the user name or password. Many providers use a separate pair for OpenVPN, shown on their website."
                : $"The VPN server rejected the sign-in: {Printable(reason)}"));
        }
        else if (message.StartsWith("AUTH_PENDING"))
            Die(new VpnException("SECOND_STEP", "This VPN server asks for a second step when signing in, which is not supported."));
        else if (message.StartsWith("RESTART") || message.StartsWith("HALT"))
            Die(new VpnException("CLOSED", "The VPN server ended the connection."));
    }

    static string Printable(string text) => new([.. text.Where(c => !char.IsControl(c)).Take(200)]);

    void Die(VpnException reason)
    {
        lock (gate)
            dead = true;
        pushed.TrySetException(reason);
        _ = pushed.Task.Exception; // it is reported through OpenAsync if that is still waiting
    }

    // ---- Packets out ------------------------------------------------------------------------------------------

    void SendControl(byte opcode, byte keyId, uint[] acknowledged, uint? id, byte[] payload)
    {
        var remote = serverSession;
        if (remote is null && acknowledged.Length > 0)
            return;
        var packet = new byte[9 + 1 + acknowledged.Length * 4 + (acknowledged.Length > 0 ? 8 : 0) + (id is null ? 0 : 4) + payload.Length];
        packet[0] = (byte)(opcode << 3 | keyId);
        session.CopyTo(packet, 1);
        packet[9] = (byte)acknowledged.Length;
        var at = 10;
        foreach (var one in acknowledged)
        {
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(at), one);
            at += 4;
        }
        if (acknowledged.Length > 0)
        {
            remote!.CopyTo(packet, at);
            at += 8;
        }
        if (id is { } number)
        {
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(at), number);
            at += 4;
        }
        payload.CopyTo(packet, at);
        lock (gate)
            if (!disposed)
                Raw(wrap.Wrap(packet));
    }

    /// <summary>Puts one packet on the wire. Called with the lock held.</summary>
    void Raw(ReadOnlySpan<byte> packet)
    {
        try
        {
            if (tcp)
            {
                Span<byte> size = stackalloc byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(size, (ushort)packet.Length);
                SendAll([.. size, .. packet]);
            }
            else
                socket.Send(packet);
            BytesSent += packet.Length;
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // Over UDP this is the same as loss on the path. A TCP connection cannot recover from it.
            dead |= tcp;
        }
    }

    void SendAll(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
            data = data[socket.Send(data)..];
    }

    public void Send(byte[] buffer, int offset, int length)
    {
        lock (gate)
        {
            if (disposed || activeKey < 0)
                return;
            SendData(buffer.AsSpan(offset, length));
            if (unansweredSince == 0)
                unansweredSince = Environment.TickCount64;
        }
    }

    void SendData(ReadOnlySpan<byte> packet)
    {
        var key = keys[activeKey]!;
        var plain = plainOut.AsSpan(0, framer.Wrap(packet, plainOut));
        int header;
        if (peerId >= 0)
        {
            BinaryPrimitives.WriteUInt32BigEndian(wireOut, (uint)(DataV2 << 3 | activeKey) << 24 | (uint)peerId & 0xffffff);
            header = 4;
        }
        else
        {
            wireOut[0] = (byte)(DataV1 << 3 | activeKey);
            header = 1;
        }
        if (key.Used == uint.MaxValue)
        {
            dead = true;
            return;
        }
        Raw(wireOut.AsSpan(0, key.Seal(wireOut, header, plain)));
        lastSent = Environment.TickCount64;
    }

    // ---- Packets in -------------------------------------------------------------------------------------------

    void ReceiveLoop()
    {
        var buffer = GC.AllocateUninitializedArray<byte>(65536 + 2);
        var plain = GC.AllocateUninitializedArray<byte>(65536);
        while (!stop.IsCancellationRequested)
        {
            int length;
            try
            {
                if (tcp)
                {
                    if (!Fill(buffer.AsSpan(0, 2)))
                        break;
                    length = BinaryPrimitives.ReadUInt16BigEndian(buffer);
                    if (!Fill(buffer.AsSpan(0, length)))
                        break;
                }
                else
                    length = socket.Receive(buffer);
            }
            catch (SocketException) when (!tcp && !stop.IsCancellationRequested)
            {
                Thread.Sleep(50);
                continue;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                break;
            }
            try
            {
                Process(buffer.AsSpan(0, length), plain);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex); // a malformed packet must not be able to stop the tunnel
            }
        }
        if (stop.IsCancellationRequested)
            return;
        var closed = new VpnException("CLOSED", "The VPN server closed the connection.");
        Die(closed);
        answered.TrySetException(closed);
        foreach (var control in controls)
            control?.Fail(new IOException(closed.Message));
    }

    bool Fill(Span<byte> into)
    {
        while (into.Length > 0)
        {
            var read = socket.Receive(into);
            if (read == 0)
                return false;
            into = into[read..];
        }
        return true;
    }

    void Process(Span<byte> packet, byte[] plain)
    {
        if (packet.Length < 2)
            return;
        var opcode = packet[0] >> 3;
        var keyId = (byte)(packet[0] & 7);
        if (opcode is DataV1 or DataV2)
        {
            DataKey? key;
            lock (gate)
                key = keys[keyId];
            var length = key?.Open(packet, opcode == DataV2 ? 4 : 1, plain) ?? -1;
            if (length < 0)
                return;
            lock (gate)
            {
                BytesReceived += packet.Length;
                lastReceived = Environment.TickCount64;
                unansweredSince = 0;
            }
            var inner = framer.Unwrap(plain.AsSpan(0, length));
            if (framer.SawCompression)
                Die(new VpnException("COMPRESSED", "The VPN server sends compressed data, which is unsafe and not supported."));
            else if (inner.Length > 0 && !inner.SequenceEqual(PingMessage) && !inner.StartsWith(ExitMessage.AsSpan(0, 16)))
                PacketReceived?.Invoke(inner);
            return;
        }
        if (opcode is not (SoftReset or Control or Acknowledge or HardResetServer) || wrap.Unwrap(packet) is not { } clear)
            return;
        var from = clear[1..9];
        if (opcode == HardResetServer)
        {
            // Only the first answer decides who the server is.
            if (keyId != 0 || serverSession is not null && !serverSession.AsSpan().SequenceEqual(from))
                return;
            serverSession ??= from;
        }
        else if (serverSession is null || !serverSession.AsSpan().SequenceEqual(from))
            return;
        ControlStream? control;
        lock (gate)
        {
            BytesReceived += packet.Length;
            if (opcode == SoftReset && IsNextKey(keyId))
                Renew(keyId);
            control = controls[keyId];
        }
        control?.Receive(clear.AsSpan(9), opcode == Acknowledge);
        if (opcode == HardResetServer)
            answered.TrySetResult();
    }

    // ---- Renewing keys ----------------------------------------------------------------------------------------

    byte NextKey => (byte)(latestKey % 7 + 1);

    bool IsNextKey(byte keyId) => activeKey >= 0 && !renewing && keyId == NextKey;

    /// <summary>Starts a new key exchange, by our own clock or because the server asked. Called with the lock held.</summary>
    void Renew(byte keyId)
    {
        renewing = true;
        latestKey = keyId;
        controls[keyId]?.Dispose();
        var control = controls[keyId] = new ControlStream(keyId, SendControl);
        _ = Task.Run(async () =>
        {
            try
            {
                await control.SendAsync(SoftReset, [], stop.Token).ConfigureAwait(false);
                _ = ReadMessagesAsync(await NegotiateAsync(control, keyId, stop.Token).WaitAsync(TimeSpan.FromSeconds(60), stop.Token).ConfigureAwait(false));
            }
            catch (Exception) when (stop.IsCancellationRequested)
            {
            }
            catch (Exception)
            {
                lock (gate)
                    dead = true; // the connection is started afresh
            }
        });
    }

    async Task TimerLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
            {
                var now = Environment.TickCount64;
                foreach (var control in controls)
                {
                    control?.Tick(now);
                    if (control is { HasFailed: true } && control == controls[latestKey])
                        lock (gate)
                            dead = true;
                }
                lock (gate)
                {
                    if (disposed)
                        return;
                    if (activeKey < 0 || dead)
                        continue;
                    if (now - lastSent > ping * 1000L)
                        SendData(PingMessage);
                    var active = keys[activeKey]!;
                    if (!renewing && (profile.RenegotiateSeconds > 0 && now - active.CreatedAt > profile.RenegotiateSeconds * 1000L || active.Used > uint.MaxValue / 2))
                        Renew(NextKey);
                    for (var i = 0; i < keys.Length; i++)
                    {
                        if (i == activeKey || keys[i] is null || now - active.CreatedAt < OldKeyLife)
                            continue;
                        keys[i]!.Dispose();
                        keys[i] = null;
                        controls[i]?.Dispose();
                        controls[i] = null;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            // Tells the server at once, so that this connection stops counting towards the account's limit.
            if (activeKey >= 0 && !dead && !tcp)
                SendData(ExitMessage);
            disposed = true;
            activeKey = -1;
            stop.Cancel();
            socket.Dispose();
            foreach (var key in keys)
                key?.Dispose();
        }
        foreach (var control in controls)
            control?.Dispose();
        clientCertificate?.Dispose();
    }
}
