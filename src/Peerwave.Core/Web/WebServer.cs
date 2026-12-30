using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Peerwave.Core.Rss;
using Peerwave.Core.Search;
using Peerwave.Core.Session;

namespace Peerwave.Core.Web;

/// <summary>What the web interface can reach. <see cref="Vpn"/> describes the tunnel without exposing credentials.</summary>
public sealed record WebContext(TorrentSession Session, RssService Rss, SearchService Search, Func<AppSettings, Task> ApplySettings, Action Shutdown, Func<object> Vpn);

/// <summary>Remote control over HTTP. It speaks the qBittorrent Web API (version 2) so that existing remotes and media managers work.</summary>
public sealed class WebServer(WebContext context) : IAsyncDisposable
{
    const string CookieName = "SID";
    static readonly byte[] Page = ReadPage();

    readonly ConcurrentDictionary<string, WebSession> sessions = new();
    readonly ConcurrentDictionary<IPAddress, (int Failures, DateTimeOffset Until)> failures = new();
    readonly WebApi api = new(context);
    WebApplication? app;

    AppSettings Settings => context.Session.Settings;
    public string? Address { get; private set; }

    static byte[] ReadPage()
    {
        using var stream = typeof(WebServer).Assembly.GetManifestResourceStream("index.html")!;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    public async Task StartAsync()
    {
        var s = Settings;
        if (s.WebPasswordHash.Length == 0)
            throw new InvalidOperationException("Set a password before turning on the web interface.");
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        if (IsExposed(s))
            Log.Warn("The web interface can be reached from the network without encryption. Create a certificate in Settings, under Remote access.");
        var certificate = s.WebCertificatePath.Length == 0 ? null : X509CertificateLoader.LoadPkcs12FromFile(s.WebCertificatePath, s.WebCertificatePassword);
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 64 << 20;
            void Https(ListenOptions o)
            {
                if (certificate is not null)
                    o.UseHttps(certificate);
            }
            if (s.WebAddress is "" or "*" or "0.0.0.0" or "::")
                k.ListenAnyIP(s.WebPort, Https);
            else
                k.Listen(IPAddress.Parse(s.WebAddress), s.WebPort, Https);
        });
        if (certificate is not null)
            builder.WebHost.UseKestrelHttpsConfiguration();
        var next = builder.Build();
        next.Run(HandleAsync);
        await next.StartAsync().ConfigureAwait(false);
        app = next;
        Address = $"{(certificate is null ? "http" : "https")}://{(s.WebAddress is "" or "*" or "0.0.0.0" or "::" ? "localhost" : s.WebAddress)}:{s.WebPort}";
        Log.Info($"The web interface is at {Address}");
    }

    /// <summary>Whether passwords and traffic can cross the network in the clear.</summary>
    public static bool IsExposed(AppSettings s) => s.WebCertificatePath.Length == 0 && !(IPAddress.TryParse(s.WebAddress, out var address) && IPAddress.IsLoopback(address));

    /// <summary>
    /// Makes a certificate for this computer. Nobody vouches for it, so browsers warn on the first visit. The fingerprint
    /// tells whether it is the right one.
    /// </summary>
    public static (string Password, string Fingerprint) CreateCertificate(string path)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var name = new X500DistinguishedNameBuilder();
        name.AddCommonName("Peerwave on " + Environment.MachineName);
        var request = new CertificateRequest(name.Build(), key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        foreach (var host in (string[])["localhost", Environment.MachineName, Environment.MachineName + ".local"])
            names.AddDnsName(host);
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false)); // only for servers
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(820)); // Apple devices refuse more than 825
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pkcs12, password));
        return (password, string.Join(':', certificate.GetCertHash(HashAlgorithmName.SHA256).Select(b => b.ToString("X2"))));
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref app, null) is not { } running)
            return;
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await running.StopAsync(quick.Token).ConfigureAwait(false);
        await running.DisposeAsync().ConfigureAwait(false);
        sessions.Clear();
        Address = null;
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    // ---- Requests ---------------------------------------------------------------------------------------------

    async Task HandleAsync(HttpContext http)
    {
        var headers = http.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "SAMEORIGIN";
        headers["Referrer-Policy"] = "same-origin";
        headers.CacheControl = "no-store";
        foreach (var line in Settings.WebHeaders)
            if (line.IndexOf(':') is var colon and > 0 && line.AsSpan(0, colon).IndexOfAnyExcept(HeaderName) < 0 && line.All(c => c is >= ' ' and < (char)127))
                headers[line[..colon]] = line[(colon + 1)..].Trim();
        if (!IsKnownHost(http.Request.Host.Host) || !IsSameOrigin(http.Request))
        {
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        var path = http.Request.Path.Value ?? "/";
        if (!path.StartsWith("/api/v2/", StringComparison.Ordinal))
        {
            if (Settings.WebFolder.Length > 0)
            {
                await ServeFileAsync(http, path).ConfigureAwait(false);
                return;
            }
            if (path is not ("/" or "/index.html") || !HttpMethods.IsGet(http.Request.Method))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            http.Response.ContentType = "text/html; charset=utf-8";
            headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'; img-src data:; form-action 'self'; frame-ancestors 'self'";
            await http.Response.Body.WriteAsync(Page).ConfigureAwait(false);
            return;
        }

        // Until someone has signed in, only a name and a password are read.
        var action = path["/api/v2/".Length..];
        if (action == "auth/login")
        {
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                size.MaxRequestBodySize = 16 << 10;
            await LoginAsync(http).ConfigureAwait(false);
            return;
        }
        if (Authorise(http) is not { } session)
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            await http.Response.WriteAsync("Forbidden").ConfigureAwait(false);
            return;
        }
        if (action == "auth/logout")
        {
            if (session.Id is { } id)
                sessions.TryRemove(id, out _);
            http.Response.Cookies.Delete(CookieName);
            return;
        }
        if (WebApi.Changes(action) && !HttpMethods.IsPost(http.Request.Method))
        {
            http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }
        await RespondAsync(http, action, await ReadAsync(http.Request).ConfigureAwait(false), session).ConfigureAwait(false);
    }

    static readonly System.Buffers.SearchValues<char> HeaderName = System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");
    static readonly Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider Types = new();

    /// <summary>Serves another web interface. As such interfaces expect, "private" needs a login and "public" does not.</summary>
    async Task ServeFileAsync(HttpContext http, string path)
    {
        var relative = path is "/" ? "index.html" : path.TrimStart('/');
        foreach (var part in (string[])(Authorise(http) is not null ? ["private", "public"] : ["public"]))
        {
            var root = Path.GetFullPath(Path.Combine(Settings.WebFolder, part)) + Path.DirectorySeparatorChar;
            // A colon would name a hidden stream, and a link could lead out of the folder.
            if (relative.Contains(':') || relative.Contains('\0') || Path.GetFullPath(Path.Combine(root, relative)) is not { } file || !file.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                || new FileInfo(file) is not { Exists: true, LinkTarget: null } || !HttpMethods.IsGet(http.Request.Method))
                continue;
            http.Response.ContentType = Types.TryGetContentType(file, out var type) ? type : "application/octet-stream";
            http.Response.Headers.ContentSecurityPolicy = "default-src 'self'; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; object-src 'none'; form-action 'self'; frame-ancestors 'self'";
            await http.Response.SendFileAsync(file).ConfigureAwait(false);
            return;
        }
        http.Response.StatusCode = StatusCodes.Status404NotFound;
    }

    async Task RespondAsync(HttpContext http, string action, WebParameters parameters, WebSession session)
    {
        object? result;
        try
        {
            result = await api.RunAsync(action, parameters, session).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            http.Response.StatusCode = ex switch
            {
                WebException w => w.Status,
                KeyNotFoundException => StatusCodes.Status404NotFound,
                ArgumentException or FormatException => StatusCodes.Status400BadRequest,
                DuplicateTorrentException or InvalidOperationException or IOException => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status500InternalServerError,
            };
            if (http.Response.StatusCode == 500)
                Log.Error($"Web request {action} failed: {ex.Message}");
            await http.Response.WriteAsync(ex.Message).ConfigureAwait(false);
            return;
        }
        switch (result)
        {
            case null:
                break;
            case byte[] file:
                http.Response.ContentType = "application/x-bittorrent";
                await http.Response.Body.WriteAsync(file).ConfigureAwait(false);
                break;
            case JsonNode json:
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync(json.ToJsonString()).ConfigureAwait(false);
                break;
            default:
                http.Response.ContentType = "text/plain; charset=utf-8";
                await http.Response.WriteAsync(result.ToString()!).ConfigureAwait(false);
                break;
        }
    }

    static async Task<WebParameters> ReadAsync(HttpRequest request)
    {
        var values = request.Query.ToDictionary(q => q.Key, q => q.Value.ToString());
        var files = new List<byte[]>();
        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync().ConfigureAwait(false);
            foreach (var (key, value) in form)
                values[key] = value.ToString();
            foreach (var file in form.Files)
            {
                using var copy = new MemoryStream();
                await file.CopyToAsync(copy).ConfigureAwait(false);
                files.Add(copy.ToArray());
            }
        }
        return new WebParameters(values, files);
    }

    // ---- Access -----------------------------------------------------------------------------------------------

    /// <summary>A hostile site can point its own name at this computer; refusing unknown names stops it from reading the answers.</summary>
    bool IsKnownHost(string host)
        => IPAddress.TryParse(host.Trim('[', ']'), out _) || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) || host.Equals(Environment.MachineName + ".local", StringComparison.OrdinalIgnoreCase)
            || Settings.WebHostNames.Contains(host, StringComparer.OrdinalIgnoreCase);

    static bool IsSameOrigin(HttpRequest request)
    {
        var origin = request.Headers.Origin.ToString() is { Length: > 0 } o ? o : request.Headers.Referer.ToString();
        return origin.Length == 0 || (Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Authority.Equals(
            request.Host.Port is null ? new Uri($"{request.Scheme}://{request.Host}").Authority : request.Host.Value, StringComparison.OrdinalIgnoreCase));
    }

    static IPAddress Plain(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    static bool InRanges(IPAddress address, List<string> ranges) => ranges.Any(r => IPNetwork.TryParse(r, out var network) ? network.Contains(address) : IPAddress.TryParse(r, out var one) && one.Equals(address));

    /// <summary>The address of whoever sent the request. A forwarded address counts only when a proxy the user trusts added it, so the list is read from the end.</summary>
    IPAddress ClientOf(HttpContext http)
    {
        var address = Plain(http.Connection.RemoteIpAddress ?? IPAddress.None);
        foreach (var step in http.Request.Headers["X-Forwarded-For"].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Reverse())
        {
            if (!InRanges(address, Settings.WebTrustedProxies) || !IPAddress.TryParse(step, out var before))
                break;
            address = Plain(before);
        }
        return address;
    }

    /// <summary>A request that came through a proxy nobody vouched for is not treated as coming from this computer.</summary>
    bool NeedsNoPassword(HttpContext http)
    {
        var client = ClientOf(http);
        if (http.Request.Headers.ContainsKey("X-Forwarded-For") && Plain(http.Connection.RemoteIpAddress ?? IPAddress.None).Equals(client))
            return false;
        return (Settings.WebBypassLocalhost && IPAddress.IsLoopback(client)) || InRanges(client, Settings.WebTrustedNetworks);
    }

    WebSession? Authorise(HttpContext http)
    {
        var header = http.Request.Headers.Authorization.ToString();
        var key = http.Request.Headers["X-API-Key"].ToString() is { Length: > 0 } given ? given : header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : null;
        if (key is not null)
        {
            var client = ClientOf(http);
            if (IsBanned(client))
                return null;
            if (Settings.WebApiKeyHash.Length > 0 && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(HashKey(key)), Encoding.ASCII.GetBytes(Settings.WebApiKeyHash)))
                return sessions.GetOrAdd("key", _ => new WebSession(null));
            Fail(client);
            return null;
        }
        if (http.Request.Cookies[CookieName] is { } id && sessions.TryGetValue(id, out var session) && session.Id is not null)
        {
            if (DateTimeOffset.UtcNow - session.LastUsed < TimeSpan.FromSeconds(Math.Max(60, Settings.WebSessionSeconds)))
            {
                session.LastUsed = DateTimeOffset.UtcNow;
                return session;
            }
            sessions.TryRemove(id, out _);
        }
        return NeedsNoPassword(http) ? sessions.GetOrAdd("local", _ => new WebSession(null)) : null;
    }

    async Task LoginAsync(HttpContext http)
    {
        var client = ClientOf(http);
        if (!HttpMethods.IsPost(http.Request.Method))
        {
            http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }
        if (IsBanned(client))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            await http.Response.WriteAsync("Too many failed attempts. Try again later.").ConfigureAwait(false);
            return;
        }
        var parameters = await ReadAsync(http.Request).ConfigureAwait(false);
        // The password is always checked, so the time taken does not reveal whether the name was right.
        if (!Passwords.Verify(parameters["password"], Settings.WebPasswordHash) | parameters["username"] != Settings.WebUser)
        {
            Fail(client);
            await http.Response.WriteAsync("Fails.").ConfigureAwait(false);
            return;
        }
        failures.TryRemove(BlockOf(client), out _);
        foreach (var (key, old) in sessions)
            if (old.Id is not null && DateTimeOffset.UtcNow - old.LastUsed > TimeSpan.FromSeconds(Math.Max(60, Settings.WebSessionSeconds)))
                sessions.TryRemove(key, out _);
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        sessions[id] = new WebSession(id);
        http.Response.Cookies.Append(CookieName, id, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = http.Request.IsHttps || (http.Request.Headers["X-Forwarded-Proto"] == "https" && InRanges(Plain(http.Connection.RemoteIpAddress ?? IPAddress.None), Settings.WebTrustedProxies)), Path = "/" });
        await http.Response.WriteAsync("Ok.").ConfigureAwait(false);
    }

    /// <summary>What a lockout counts by. One IPv6 connection usually has 2^64 addresses to choose from, so that whole block counts as one.</summary>
    internal static IPAddress BlockOf(IPAddress client)
    {
        if (client.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
            return client;
        var bytes = client.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return new IPAddress(bytes);
    }

    bool IsBanned(IPAddress client) => failures.TryGetValue(BlockOf(client), out var f) && f.Failures >= Math.Max(1, Settings.WebMaxFailures) && f.Until > DateTimeOffset.UtcNow;

    void Fail(IPAddress client)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(Math.Max(1, Settings.WebBanSeconds));
        foreach (var old in failures.Where(f => f.Value.Until < DateTimeOffset.UtcNow))
            failures.TryRemove(old);
        var now = failures.AddOrUpdate(BlockOf(client), (1, until), (_, f) => f.Until < DateTimeOffset.UtcNow ? (1, until) : (f.Failures + 1, until));
        if (now.Failures == Math.Max(1, Settings.WebMaxFailures))
            Log.Warn($"{client} was locked out of the web interface after {now.Failures} failed attempts");
    }

    public static (string Key, string Hash) CreateApiKey()
    {
        var key = "qbt_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        return (key, HashKey(key));
    }

    /// <summary>A long random key needs no slow hash.</summary>
    static string HashKey(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}

sealed class WebSession(string? id)
{
    public string? Id { get; } = id;
    public DateTimeOffset LastUsed { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>The last full state this client was sent, for incremental updates.</summary>
    public (int Rid, JsonObject State) Main { get; set; } = (0, []);
    public ConcurrentDictionary<int, SearchJob> Searches { get; } = new();
}

sealed class WebParameters(Dictionary<string, string> values, List<byte[]> files)
{
    public IReadOnlyList<byte[]> Files => files;
    public string this[string name] => values.GetValueOrDefault(name) ?? "";
    public bool Has(string name) => values.ContainsKey(name);
    public string Need(string name) => values.TryGetValue(name, out var value) ? value : throw new ArgumentException($"The \"{name}\" parameter is missing.");
    public bool Flag(string name) => this[name].Equals("true", StringComparison.OrdinalIgnoreCase) || this[name] == "1";
    public bool? Maybe(string name) => this[name].Length == 0 ? null : Flag(name);
    public int Number(string name, int fallback = 0) => int.TryParse(this[name], out var n) ? n : fallback;
    public string[] List(string name, char separator = '|') => this[name].Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

sealed class WebException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

sealed class SearchJob
{
    public List<SearchResult> Results { get; } = [];
    public CancellationTokenSource Stop { get; } = new();
    public bool Running { get; set; } = true;
}
