using Microsoft.Win32;
using WinTorrent.Core.Services;
using Xunit;

namespace WinTorrent.Tests;

/// <summary>Installs a few small files with a registry key and folders of its own, so nothing on this computer changes.</summary>
public sealed class InstallationTests : IDisposable
{
    const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    readonly string root = Directory.CreateTempSubdirectory("wt-install").FullName;
    readonly string keyName = $@"Software\WinTorrent-Tests-{Guid.NewGuid():N}";
    readonly RegistryKey key;
    readonly Installation installation;
    string Source => Path.Combine(root, "source");
    string Target => Path.Combine(root, "target [1]");
    string App => Path.Combine(Target, "WinTorrent.exe");
    InstallOptions All => new(Target, true, true, true);

    public InstallationTests()
    {
        key = Registry.CurrentUser.CreateSubKey(keyName);
        installation = new() { User = key, StartMenuFolder = Path.Combine(root, "start"), DesktopFolder = Path.Combine(root, "desktop") };
        Put(Source, "WinTorrent.exe", "1");
        Put(Source, "Assets/a.png", "x");
        Put(Source, "old/gone.dll", "x");
    }

    public void Dispose()
    {
        key.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(keyName, false);
        Directory.Delete(root, true);
    }

    static void Put(string folder, string name, string text)
    {
        var file = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    string? Read(string path, string? name = null)
    {
        using var sub = key.OpenSubKey(path);
        return sub?.GetValue(name) as string;
    }

    void Write(string path, string? name, string value)
    {
        using var sub = key.CreateSubKey(path);
        sub.SetValue(name, value);
    }

    [Fact]
    public void Installs_updates_and_removes()
    {
        Write(Run, "WinTorrent", "\"C:\\old\\WinTorrent.exe\" --minimized");
        Write(@"Software\Classes\.torrent\OpenWithProgids", "Other.App", "");
        installation.Install(Source, All, "1.0.0");
        Assert.Equal(All, installation.Current);
        Assert.True(File.Exists(Path.Combine(Target, "Assets", "a.png")));
        Assert.True(File.Exists(Path.Combine(root, "start", "WinTorrent.lnk")) && File.Exists(Path.Combine(root, "desktop", "WinTorrent.lnk")));
        Assert.Equal($"\"{App}\" --open \"%1\"", Read(@"Software\Classes\WinTorrent.Magnet\shell\open\command"));
        Assert.Equal($"\"{App}\" --minimized", Read(Run, "WinTorrent"));

        File.Delete(Path.Combine(Source, "old", "gone.dll"));
        Put(Source, "WinTorrent.exe", "2");
        Put(Target, "mine.txt", "kept");
        installation.Install(Source, All with { Desktop = false }, "1.1.0");
        Assert.Equal("2", File.ReadAllText(App));
        Assert.False(Directory.Exists(Path.Combine(Target, "old")));
        Assert.False(File.Exists(Path.Combine(root, "desktop", "WinTorrent.lnk")));

        installation.Uninstall();
        Assert.Null(installation.Current);
        Assert.Equal(["mine.txt"], Directory.EnumerateFileSystemEntries(Target).Select(f => Path.GetFileName(f)!));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "start")));
        Assert.Null(Read(Run, "WinTorrent"));
        using var classes = key.OpenSubKey(@"Software\Classes")!;
        Assert.Equal([".torrent"], classes.GetSubKeyNames());
        using var types = key.OpenSubKey(@"Software\Classes\.torrent\OpenWithProgids")!;
        Assert.Equal(["Other.App"], types.GetValueNames());
        using var own = key.OpenSubKey(@"Software\WinTorrent");
        Assert.Null(own);
    }

    [Fact]
    public void Starting_with_windows_is_left_off_and_another_copy_keeps_its_links()
    {
        installation.Install(Source, All, "1.0.0");
        Assert.Null(Read(Run, "WinTorrent"));
        WindowsIntegration.RegisterHandlers(key, @"C:\portable\WinTorrent.exe");
        installation.Uninstall();
        Assert.StartsWith(@"""C:\portable\WinTorrent.exe""", Read(@"Software\Classes\WinTorrent.Torrent\shell\open\command"));
    }

    [Fact]
    public void Links_set_up_later_survive_an_update()
    {
        installation.Install(Source, All with { Links = false }, "1.0.0");
        Assert.False(installation.Current!.Links);
        WindowsIntegration.RegisterHandlers(key, App);
        installation.Install(Source, installation.Current!, "1.1.0");
        Assert.True(WindowsIntegration.HandlesLinks(key, App));
    }

    [Fact]
    public void Moves_to_another_folder()
    {
        installation.Install(Source, All, "1.0.0");
        var other = Path.Combine(root, "other");
        installation.Install(Source, All with { Folder = other }, "1.0.0");
        Assert.False(Directory.Exists(Target));
        Assert.Equal(other, installation.Current!.Folder);
    }

    [Fact]
    public void Refuses_folders_of_other_things()
    {
        Put(Target, "WinTorrent.exe", "somebody else's");
        foreach (var folder in (string[])[Target, @"C:\", "relative", "", Path.Combine(Source, "sub"), Source, root])
            Assert.Throws<IOException>(() => installation.Install(Source, All with { Folder = folder }, "1.0.0"));
        Assert.Equal("somebody else's", File.ReadAllText(App));
        Assert.Null(installation.Current);
    }

    [Fact]
    public void A_damaged_list_does_not_reach_other_folders()
    {
        installation.Install(Source, All, "1.0.0");
        Put(root, "precious.txt", "x");
        File.AppendAllLines(Path.Combine(Target, "installed-files.txt"), [@"..\precious.txt", Path.Combine(root, "precious.txt")]);
        installation.Uninstall();
        Assert.True(File.Exists(Path.Combine(root, "precious.txt")));
    }
}
