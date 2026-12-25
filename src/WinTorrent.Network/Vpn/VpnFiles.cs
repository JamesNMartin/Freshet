using System.IO.Compression;
using WinTorrent.Network.OpenVpn;
using WinTorrent.Network.WireGuard;

namespace WinTorrent.Network.Vpn;

/// <summary>Reads the configuration files that VPN providers let their customers download, alone or in a zip.</summary>
public static class VpnFiles
{
    const int MaxSize = 256 * 1024, MaxCount = 5000;

    /// <summary>Reads and checks every file. Throws <see cref="VpnException"/> naming the first one that cannot be used.</summary>
    public static IReadOnlyList<VpnFile> Read(IEnumerable<string> paths)
    {
        var found = new Dictionary<string, VpnFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                ReadZip(path, found);
            else
                Add(found, Path.GetFileNameWithoutExtension(path), Limited(() => File.OpenRead(path), path),
                    name => Path.Combine(Path.GetDirectoryName(path)!, name) is var sibling && File.Exists(sibling) ? Limited(() => File.OpenRead(sibling), name) : null);
        }
        return found.Count > 0 ? [.. found.Values.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)]
            : throw new VpnException("BAD_FILE", "There is no WireGuard (.conf) or OpenVPN (.ovpn) file in there.");
    }

    static void ReadZip(string path, Dictionary<string, VpnFile> found)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            foreach (var entry in zip.Entries.Where(e => Path.GetExtension(e.Name).ToLowerInvariant() is ".ovpn" or ".conf"))
            {
                if (found.Count >= MaxCount)
                    throw new VpnException("BAD_FILE", $"The zip holds more than {MaxCount} files. Add only the ones you need.");
                var folder = entry.FullName[..^entry.Name.Length];
                Add(found, Path.GetFileNameWithoutExtension(entry.Name), Limited(entry.Open, entry.Name),
                    name => zip.GetEntry(folder + name) is { } sibling ? Limited(sibling.Open, name) : null);
            }
        }
        catch (InvalidDataException)
        {
            throw new VpnException("BAD_FILE", $"\"{Path.GetFileName(path)}\" is not a valid zip file.");
        }
    }

    static string Limited(Func<Stream> open, string name)
    {
        using var stream = open();
        var buffer = new byte[MaxSize + 1];
        var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        if (length > MaxSize)
            throw new VpnException("BAD_FILE", $"\"{Path.GetFileName(name)}\" is too large to be a VPN file.");
        return System.Text.Encoding.UTF8.GetString(buffer, 0, length);
    }

    static void Add(Dictionary<string, VpnFile> found, string name, string text, Func<string, string?> sibling)
    {
        try
        {
            if (WireGuardFile.Looks(text))
                WireGuardFile.Parse(text);
            else
                OpenVpnProfile.Parse(text = OpenVpnProfile.Embed(text, sibling));
        }
        catch (VpnException ex)
        {
            throw new VpnException(ex.Code, $"\"{name}\" cannot be used. {ex.Message}");
        }
        var unique = name;
        for (var i = 2; found.ContainsKey(unique); i++)
            unique = $"{name} ({i})";
        found[unique] = new VpnFile(unique, text);
    }

    /// <summary>True if any of the files needs a user name and password that is not in the file itself.</summary>
    public static bool NeedLogin(IEnumerable<VpnFile> files)
        => files.Any(f => !WireGuardFile.Looks(f.Text) && OpenVpnProfile.Parse(f.Text) is { NeedsLogin: true, OwnLogin: null });
}
