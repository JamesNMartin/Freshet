using System.Globalization;
using System.Text;

namespace WinTorrent.Network.OpenVpn;

public sealed record OpenVpnRemote(string Host, int Port, bool Tcp);

/// <summary>How packets are framed for compression. Nothing is ever compressed here; only the framing has to match.</summary>
enum Framing { None, Lzo, Swap, V2 }

/// <summary>
/// The parts of an .ovpn file this client acts on. Commands, scripts and plugins in a file are never run, and options that
/// would weaken or redirect the connection in a way this client does not support make the file fail instead of being skipped.
/// </summary>
public sealed class OpenVpnProfile
{
    static readonly string[] InlineTags = ["ca", "cert", "key", "tls-auth", "tls-crypt", "tls-crypt-v2", "auth-user-pass", "extra-certs", "pkcs12", "crl-verify", "secret", "dh", "connection", "peer-fingerprint"];
    static readonly string[] FileOptions = ["ca", "cert", "key", "tls-auth", "tls-crypt", "tls-crypt-v2", "extra-certs"];
    internal static readonly string[] KnownCiphers = ["AES-256-GCM", "AES-128-GCM", "CHACHA20-POLY1305", "AES-192-GCM", "AES-256-CBC", "AES-192-CBC", "AES-128-CBC"];

    readonly Dictionary<string, string> inline = new(StringComparer.OrdinalIgnoreCase);

    public List<OpenVpnRemote> Remotes { get; } = [];
    public bool RemoteRandom { get; private set; }
    public bool NeedsLogin { get; private set; }

    internal string? Ca => Inline("ca");
    internal string? Certificate => Inline("cert");
    internal string? Key => Inline("key");
    internal string? ExtraCertificates => Inline("extra-certs");
    internal string? TlsAuth => Inline("tls-auth");
    internal string? TlsCrypt => Inline("tls-crypt");
    internal string? TlsCryptV2 => Inline("tls-crypt-v2");
    internal int? KeyDirection { get; private set; }
    internal List<string> Ciphers { get; } = [];
    internal string? FallbackCipher { get; private set; }
    internal string Auth { get; private set; } = "SHA1";
    internal Framing Framing { get; private set; }
    internal bool FramingDeclared { get; private set; }
    internal int Fragment { get; private set; }
    internal int TunMtu { get; private set; } = 1500;
    internal int Ping { get; private set; }
    internal int PingRestart { get; private set; }
    internal int RenegotiateSeconds { get; private set; } = 3600;
    internal string? VerifyName { get; private set; }
    internal string VerifyNameType { get; private set; } = "subject";
    internal List<string> Fingerprints { get; } = [];

    /// <summary>A user name and password written into the file itself.</summary>
    internal (string? User, string? Password)? OwnLogin
        => Inline("auth-user-pass")?.Split('\n', StringSplitOptions.RemoveEmptyEntries) is { Length: >= 2 } lines ? (lines[0], lines[1]) : null;

    string? Inline(string tag) => inline.GetValueOrDefault(tag);

    static VpnException Bad(string message) => new("BAD_FILE", message);

    /// <summary>Splits a line the way OpenVPN does: quotes, backslashes, and comments that start with # or ;.</summary>
    internal static List<string> Words(string line)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        var quote = '\0';
        var started = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\\' && quote != '\'' && i + 1 < line.Length)
            {
                word.Append(line[++i]);
                started = true;
            }
            else if (quote != '\0')
            {
                if (c == quote)
                    quote = '\0';
                else
                    word.Append(c);
            }
            else if (c is '"' or '\'')
                (quote, started) = (c, true);
            else if (char.IsWhiteSpace(c))
            {
                if (started)
                    words.Add(word.ToString());
                word.Clear();
                started = false;
            }
            else if (c is '#' or ';' && !started)
                break;
            else
            {
                word.Append(c);
                started = true;
            }
        }
        if (started)
            words.Add(word.ToString());
        return words;
    }

    /// <summary>
    /// Replaces references to key and certificate files with their content. Only plain file names are looked up, so a file
    /// from elsewhere cannot point at anything outside its own folder.
    /// </summary>
    public static string Embed(string text, Func<string, string?> readSibling)
    {
        var result = new StringBuilder();
        string? open = null;
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            var trimmed = line.Trim();
            if (open is not null || (trimmed.StartsWith('<') && !trimmed.StartsWith("</")))
            {
                open = trimmed.Equals("</" + open + ">", StringComparison.OrdinalIgnoreCase) ? null : open ?? trimmed.Trim('<', '>');
                result.Append(line).Append('\n');
                continue;
            }
            var words = trimmed.Length == 0 ? [] : Words(trimmed);
            if (words.Count < 2 || !FileOptions.Contains(words[0], StringComparer.OrdinalIgnoreCase) || words[1] == "[inline]")
            {
                result.Append(line).Append('\n');
                continue;
            }
            var name = words[1].Replace('\\', '/').Split('/')[^1];
            var content = readSibling(name) ?? throw Bad($"The file refers to \"{name}\", which is not next to it. Put both in the same folder and add it again.");
            result.Append($"<{words[0]}>\n{content.ReplaceLineEndings("\n").TrimEnd()}\n</{words[0]}>\n");
            if (words.Count > 2 && words[0].Equals("tls-auth", StringComparison.OrdinalIgnoreCase))
                result.Append($"key-direction {words[2]}\n");
        }
        return result.ToString();
    }

    public static OpenVpnProfile Parse(string text)
    {
        var profile = new OpenVpnProfile();
        profile.Read(text);
        profile.Check();
        return profile;
    }

    void Read(string text)
    {
        var port = 1194;
        var tcp = false;
        var remotes = new List<(string Host, int? Port, bool? Tcp)>();
        var lines = text.ReplaceLineEndings("\n").Split('\n');

        void Option(List<string> w, bool inConnection)
        {
            string Arg(int i) => i < w.Count ? w[i] : "";
            int Number(int i) => int.TryParse(Arg(i), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw Bad($"The line \"{string.Join(' ', w)}\" is not valid.");
            static bool IsTcp(string protocol) => protocol.StartsWith("tcp", StringComparison.OrdinalIgnoreCase);
            var name = w[0].TrimStart('-').ToLowerInvariant();
            switch (name)
            {
                case "remote":
                    remotes.Add((Arg(1), w.Count > 2 ? Number(2) : null, w.Count > 3 ? IsTcp(w[3]) : null));
                    break;
                case "port" or "rport":
                    port = Number(1);
                    break;
                case "proto":
                    if (inConnection && remotes.Count > 0)
                        remotes[^1] = remotes[^1] with { Tcp = remotes[^1].Tcp ?? IsTcp(Arg(1)) };
                    else
                        tcp = IsTcp(Arg(1));
                    break;
                case "remote-random":
                    RemoteRandom = true;
                    break;
                case "dev" or "dev-type":
                    if (Arg(1).StartsWith("tap", StringComparison.OrdinalIgnoreCase))
                        throw Bad("This file uses a \"tap\" (Ethernet) connection. Only \"tun\" connections are supported.");
                    break;
                case "secret":
                    throw Bad("This file uses a static key instead of certificates, which is not supported.");
                case "http-proxy" or "socks-proxy":
                    throw Bad("This file connects through another proxy, which is not supported.");
                case "static-challenge":
                    throw Bad("This server asks for a second code when signing in, which is not supported.");
                case "scramble":
                    throw Bad("This file uses a modified OpenVPN protocol (\"scramble\"), which is not supported. Ask your provider for a standard file.");
                case "pkcs12":
                    throw Bad("This file uses a PKCS #12 bundle, which is not supported. Use separate certificate and key files.");
                case "auth-user-pass":
                    NeedsLogin = true;
                    break;
                case "key-direction":
                    KeyDirection = Number(1);
                    break;
                case "cipher":
                    FallbackCipher ??= Arg(1).ToUpperInvariant();
                    break;
                case "data-ciphers-fallback":
                    FallbackCipher = Arg(1).ToUpperInvariant();
                    break;
                case "data-ciphers" or "ncp-ciphers":
                    Ciphers.Clear();
                    Ciphers.AddRange(Arg(1).ToUpperInvariant().Split(':').Select(c => c.TrimStart('?')).SelectMany(c => c == "DEFAULT" ? KnownCiphers[..3] : [c]).Where(KnownCiphers.Contains));
                    break;
                case "auth":
                    Auth = Arg(1).ToUpperInvariant();
                    break;
                case "comp-lzo" or "compress":
                    (Framing, FramingDeclared) = (FramingFor(name, Arg(1)), true);
                    break;
                case "fragment":
                    Fragment = Number(1);
                    break;
                case "tun-mtu":
                    TunMtu = Number(1);
                    break;
                case "ping":
                    Ping = Number(1);
                    break;
                case "ping-restart":
                    PingRestart = Number(1);
                    break;
                case "keepalive":
                    (Ping, PingRestart) = (Number(1), Number(2));
                    break;
                case "reneg-sec":
                    RenegotiateSeconds = Number(1);
                    break;
                case "verify-x509-name":
                    (VerifyName, VerifyNameType) = (Arg(1), w.Count > 2 ? w[2].ToLowerInvariant() : "subject");
                    break;
                case "peer-fingerprint":
                    Fingerprints.Add(Arg(1).Replace(":", "").ToUpperInvariant());
                    break;
            }
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim().TrimStart('\uFEFF');
            if (line.StartsWith('<') && line.EndsWith('>'))
            {
                var tag = line.Trim('<', '>').ToLowerInvariant();
                if (!InlineTags.Contains(tag))
                    throw Bad($"The section \"{line}\" is not supported.");
                var body = new StringBuilder();
                while (++i < lines.Length && !lines[i].Trim().Equals("</" + tag + ">", StringComparison.OrdinalIgnoreCase))
                    body.Append(lines[i].Trim()).Append('\n');
                if (i >= lines.Length)
                    throw Bad($"The section \"{line}\" has no end.");
                if (tag == "connection")
                {
                    foreach (var words in body.ToString().Split('\n').Select(Words).Where(w => w.Count > 0).OrderBy(w => w[0] != "remote"))
                        Option(words, true);
                }
                else if (tag == "peer-fingerprint")
                    Fingerprints.AddRange(body.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(f => f.Replace(":", "").ToUpperInvariant()));
                else if (tag is "secret" or "pkcs12")
                    Option([tag], false);
                else
                {
                    inline[tag] = body.ToString();
                    NeedsLogin |= tag == "auth-user-pass";
                }
                continue;
            }
            var option = Words(line);
            if (option.Count == 0)
                continue;
            if (FileOptions.Contains(option[0], StringComparer.OrdinalIgnoreCase) && option.Count > 1 && option[1] != "[inline]")
                throw Bad($"The file refers to \"{option[1]}\". Its content has to be inside the file.");
            Option(option, false);
        }
        Remotes.AddRange(remotes.Select(r => new OpenVpnRemote(r.Host, r.Port ?? port, r.Tcp ?? tcp)));
    }

    internal static Framing FramingFor(string option, string argument) => (option, argument) switch
    {
        ("comp-lzo", _) => Framing.Lzo,
        (_, "stub-v2" or "lz4-v2" or "migrate") => Framing.V2,
        (_, "lzo") => Framing.Lzo,
        _ => Framing.Swap, // "compress" on its own, "stub" and "lz4"
    };

    void Check()
    {
        if (Remotes.Count == 0 || Remotes.Exists(r => r.Host.Length == 0 || r.Port is < 1 or > 65535))
            throw Bad("The file does not name a server to connect to.");
        if (Ca is null && Fingerprints.Count == 0)
            throw Bad("The file has no certificate authority (\"ca\"), so the server could not be verified.");
        if (Certificate is null != Key is null)
            throw Bad("The file has a certificate without its key, or the other way round.");
        if (Key?.Contains("ENCRYPTED") == true)
            throw Bad("The private key in this file is protected by a password, which is not supported. Remove the password first, for example with \"openssl pkey\".");
        if (TlsAuth is not null)
            StaticKey.Parse(TlsAuth);
        if (TlsCrypt is not null)
            StaticKey.Parse(TlsCrypt);
        if (OpenVpnCrypto.HashName(Auth) is null)
            throw Bad($"The file uses \"auth {Auth}\", which is not supported.");
        if (Ciphers.Count == 0)
            Ciphers.AddRange(KnownCiphers[..3]);
        // A server that is too old to agree on a cipher uses the one in the file.
        if (FallbackCipher is not null && KnownCiphers.Contains(FallbackCipher) && !Ciphers.Contains(FallbackCipher))
            Ciphers.Add(FallbackCipher);
    }
}
