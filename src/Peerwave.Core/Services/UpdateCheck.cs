using Peerwave.Core.Session;
using Peerwave.Network;

namespace Peerwave.Core.Services;

public sealed record NewRelease(Version Version, string Page);

/// <summary>
/// Compares this version with the latest release on GitHub, over the torrent network. It only tells: the files are not signed,
/// so downloading and running one is left to the user.
/// </summary>
public sealed class UpdateCheck(TorrentSession session, string latest = UpdateCheck.Latest, Version? current = null)
{
    /// <summary>
    /// Answers with a redirect to the release's page. GitHub's API would tell the same, but it allows few requests from one
    /// address, and everybody on a VPN server shares one. The repository still has the app's former name here: GitHub
    /// redirects from it once the repository is renamed, while the new name would find nothing before that.
    /// </summary>
    const string Latest = "https://github.com/JamesNMartin/Freshet/releases/latest";
    const string Tag = "/releases/tag/";

    public Version Current { get; } = Three(current ?? typeof(UpdateCheck).Assembly.GetName().Version!);

    /// <summary>The newer release the last successful check found, if there was one.</summary>
    public NewRelease? Available { get; private set; }

    /// <summary>Returns the latest release if it is newer than this version. Throws when that cannot be found out.</summary>
    public async Task<NewRelease?> CheckAsync(CancellationToken token = default)
    {
        var network = session.Network;
        if (!network.IsReady)
            throw new NetworkBlockedException("Peerwave looks for updates over the same connection as your torrents, and that is not available right now.");
        using var http = network.CreateHttpClient(allowRedirects: false);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Peerwave");
        var address = new Uri(latest);
        for (var hop = 0; hop < 5; hop++) // a renamed repository adds one
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, address);
            using var response = await http.SendAsync(request, token).ConfigureAwait(false);
            if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } target)
            {
                response.EnsureSuccessStatusCode();
                break;
            }
            var next = new Uri(address, target);
            if (next.Scheme != address.Scheme || next.Authority != address.Authority)
                break;
            address = next;
            if (address.AbsolutePath.IndexOf(Tag, StringComparison.Ordinal) is not (> 0 and var at))
                continue;
            var version = ParseVersion(address.AbsolutePath[(at + Tag.Length)..]) ?? throw new FormatException("The latest release has no version number.");
            return Available = version > Current ? new NewRelease(version, address.AbsoluteUri) : null;
        }
        throw new FormatException("GitHub did not name a latest release.");
    }

    /// <summary>Reads a tag such as v0.6.0. Null if it is anything else.</summary>
    internal static Version? ParseVersion(string tag)
        => Version.TryParse(tag.StartsWith('v') ? tag[1..] : tag, out var version) ? Three(version) : null;

    /// <summary>Missing parts count as zero, which <see cref="Version"/> itself would sort below zero.</summary>
    static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));
}
