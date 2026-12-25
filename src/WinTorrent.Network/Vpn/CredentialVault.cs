using System.Security.Cryptography;
using System.Text.Json;

namespace WinTorrent.Network.Vpn;

public sealed record MullvadCredentials(string Account, string DeviceId, string DeviceName, string PrivateKey, string IPv4, string IPv6);

/// <summary>One VPN the user has set up. Which of the secrets are present depends on the kind.</summary>
public sealed record SavedVpn(string Id, VpnKind Kind, string Name)
{
    public string Location { get; init; } = "";
    public MullvadCredentials? Mullvad { get; init; }
    public string? User { get; init; }
    public string? Password { get; init; }
    public string? PrivateKey { get; init; }
    public IReadOnlyList<VpnFile> Files { get; init; } = [];

    /// <summary>Leaves the secrets out, so that they cannot end up in a log by accident.</summary>
    public override string ToString() => Name;
}

public sealed record SavedVpns(string? ActiveId, IReadOnlyList<SavedVpn> Items)
{
    public static readonly SavedVpns None = new(null, []);
}

/// <summary>Stores VPN logins encrypted with Windows DPAPI, so only this Windows user on this PC can read them.</summary>
public sealed class CredentialVault(string path)
{
    static readonly byte[] Purpose = "WinTorrent.Mullvad.v1"u8.ToArray(); // the name predates other providers; changing it would lose logins

    public SavedVpns Load()
    {
        try
        {
            if (!File.Exists(path))
                return SavedVpns.None;
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Purpose, DataProtectionScope.CurrentUser);
            using var document = JsonDocument.Parse(plain);
            // Up to version 0.3 the file held a single Mullvad login and nothing else.
            if (document.RootElement.TryGetProperty(nameof(MullvadCredentials.Account), out _))
                return new SavedVpns("mullvad", [new SavedVpn("mullvad", VpnKind.Mullvad, "Mullvad") { Mullvad = document.Deserialize<MullvadCredentials>() }]);
            return document.Deserialize<SavedVpns>() is { Items: not null } saved ? saved : SavedVpns.None;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
        {
            return SavedVpns.None; // unreadable means signed out, never "carry on without the VPN"
        }
    }

    public void Save(SavedVpns saved)
    {
        if (saved.Items.Count == 0)
        {
            File.Delete(path);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sealedBytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(saved), Purpose, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(path + ".tmp", sealedBytes);
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
