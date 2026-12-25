using System.Security.Cryptography;
using System.Text.Json;

namespace WinTorrent.Network.Mullvad;

public sealed record MullvadCredentials(string Account, string DeviceId, string DeviceName, string PrivateKey, string IPv4, string IPv6);

/// <summary>Stores the VPN login encrypted with Windows DPAPI, so only this Windows user on this PC can read it.</summary>
public sealed class CredentialVault(string path)
{
    static readonly byte[] Purpose = "WinTorrent.Mullvad.v1"u8.ToArray();

    public MullvadCredentials? Load()
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Purpose, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<MullvadCredentials>(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
        {
            return null; // unreadable means signed out, never "carry on without the VPN"
        }
    }

    public void Save(MullvadCredentials credentials)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sealedBytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(credentials), Purpose, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(path + ".tmp", sealedBytes);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    public void Clear() => File.Delete(path);
}
