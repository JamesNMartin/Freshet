using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace Peerwave.Core.Services;

/// <summary>
/// The app was called WinTorrent up to version 0.5.0 and Freshet up to 0.7. This finds what those versions left and takes
/// it over. Unrelated apps have the same names, so everything is checked to be ours first.
/// </summary>
public static class FormerName
{
    /// <summary>The latest one first.</summary>
    public static IReadOnlyList<string> All { get; } = ["Freshet", "WinTorrent"];

    /// <summary>What the program files and the list of installed apps give as the publisher, under each name.</summary>
    internal static string Publisher(string name) => name + " contributors";

    /// <summary>Names the mutex and the pipe of the copy that uses a data folder.</summary>
    public static string InstanceId(string app, string dataDirectory) => app + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dataDirectory.ToUpperInvariant())))[..16];

    /// <summary>
    /// Moves the settings, torrents and VPN sign-ins to the folder of the new name, unless that has some. Of several former
    /// folders beside it, the one of the latest name is taken. Moved, not copied: two copies would use the same VPN device.
    /// </summary>
    public static bool MoveData(string to)
    {
        if (HasData(to))
            return false;
        foreach (var name in All)
        {
            var from = Path.Combine(Path.GetDirectoryName(to)!, name);
            if (!File.Exists(Path.Combine(from, "settings.json")) || !Directory.Exists(Path.Combine(from, "engine")))
                continue;
            using var single = new Mutex(false, @"Local\" + InstanceId(name, from), out var free);
            if (!free)
                throw new IOException(Installation.RunningText(name));
            // Anything else there would hide the old settings, and is not ours to move.
            if (Directory.Exists(to) && Directory.EnumerateFileSystemEntries(to).Any())
                throw new IOException($"The settings of {name} cannot be moved to {to}, because another app keeps files there. Move those files away, then try again.");
            if (Directory.Exists(to))
                Directory.Delete(to);
            Directory.Move(from, to);
            return true;
        }
        return false;
    }

    /// <summary>Whether a folder has data of this app, and not only of another one with the same name.</summary>
    public static bool HasData(string folder) => File.Exists(Path.Combine(folder, "settings.json")) || Directory.Exists(Path.Combine(folder, "engine"));

    /// <summary>Whether a program with the current or a former name of the app is the app.</summary>
    internal static bool IsOurs(string program)
    {
        try
        {
            return FileVersionInfo.GetVersionInfo(program).LegalCopyright == Publisher(Path.GetFileNameWithoutExtension(program));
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
        foreach (var name in All)
        {
            string? command;
            using (var key = user.OpenSubKey($@"Software\Classes\{name}.Torrent\shell\open\command"))
                command = key?.GetValue(null) as string;
            if (command?.Split('"') is not ["", var old, ..] || !IsFormerProgram(old, name))
                continue;
            WindowsIntegration.UnregisterHandlers(user, old, name);
            WindowsIntegration.RegisterHandlers(user, program);
        }
    }

    internal static void TakeOverStart(RegistryKey user, string program)
    {
        using var run = user.OpenSubKey(WindowsIntegration.RunKey, true);
        foreach (var name in All)
        {
            if ((run?.GetValue(name) as string)?.Split('"') is not ["", var old, ..] || !IsFormerProgram(old, name))
                continue;
            run.DeleteValue(name);
            run.SetValue(WindowsIntegration.AppName, WindowsIntegration.StartCommand(program));
        }
    }

    static bool IsFormerProgram(string path, string name) => Path.GetFileName(path).Equals(name + ".exe", StringComparison.OrdinalIgnoreCase);
}
