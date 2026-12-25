using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace Freshet.Core.Services;

/// <summary>
/// Up to version 0.5.0 the app was called WinTorrent. This finds what those versions left and takes it over. An unrelated
/// app has the same name, so everything is checked to be ours first.
/// </summary>
public static class FormerName
{
    public const string Name = "WinTorrent";
    internal const string Publisher = "WinTorrent contributors";

    /// <summary>Names the mutex and the pipe of the copy that uses a data folder.</summary>
    public static string InstanceId(string app, string dataDirectory) => app + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dataDirectory.ToUpperInvariant())))[..16];

    /// <summary>
    /// Moves the settings, torrents and VPN sign-ins to the folder of the new name, unless that exists. Moved, not copied:
    /// two copies would use the same VPN device.
    /// </summary>
    public static bool MoveData(string from, string to)
    {
        if (Directory.Exists(to) || !File.Exists(Path.Combine(from, "settings.json")) || !Directory.Exists(Path.Combine(from, "engine")))
            return false;
        using var single = new Mutex(false, @"Local\" + InstanceId(Name, from), out var free);
        if (!free)
            throw new IOException(Installation.RunningText(Name));
        Directory.Move(from, to);
        return true;
    }

    internal static bool IsOurs(string program)
    {
        try
        {
            return FileVersionInfo.GetVersionInfo(program).LegalCopyright == Publisher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Points the start with Windows, and the links if they were set up, to this program.</summary>
    public static void TakeOverRegistration(string program) => TakeOverRegistration(Registry.CurrentUser, program);

    internal static void TakeOverRegistration(RegistryKey user, string program)
    {
        TakeOverStart(user, program);
        string? command;
        using (var key = user.OpenSubKey($@"Software\Classes\{Name}.Torrent\shell\open\command"))
            command = key?.GetValue(null) as string;
        if (command?.Split('"') is not ["", var old, ..] || !IsFormerProgram(old))
            return;
        WindowsIntegration.UnregisterHandlers(user, old, Name);
        WindowsIntegration.RegisterHandlers(user, program);
    }

    internal static void TakeOverStart(RegistryKey user, string program)
    {
        using var run = user.OpenSubKey(WindowsIntegration.RunKey, true);
        if ((run?.GetValue(Name) as string)?.Split('"') is not ["", var old, ..] || !IsFormerProgram(old))
            return;
        run.DeleteValue(Name);
        run.SetValue(WindowsIntegration.AppName, WindowsIntegration.StartCommand(program));
    }

    static bool IsFormerProgram(string path) => Path.GetFileName(path).Equals(Name + ".exe", StringComparison.OrdinalIgnoreCase);
}
