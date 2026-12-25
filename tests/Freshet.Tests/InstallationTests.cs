using Microsoft.Win32;
using Freshet.Core.Services;
using Xunit;

namespace Freshet.Tests;

/// <summary>Installs a few small files with a registry key and folders of its own, so nothing on this computer changes.</summary>
public sealed class InstallationTests : IDisposable
{
    const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    readonly string root = Directory.CreateTempSubdirectory("wt-install").FullName;
    readonly string keyName = $@"Software\Freshet-Tests-{Guid.NewGuid():N}";
    readonly RegistryKey key;
    readonly Installation installation;
    string Source => Path.Combine(root, "source");
    string Target => Path.Combine(root, "target [1]");
    string App => Path.Combine(Target, "Freshet.exe");
    InstallOptions All => new(Target, true, true, true);

    public InstallationTests()
    {
        key = Registry.CurrentUser.CreateSubKey(keyName);
        installation = new() { User = key, StartMenuFolder = Path.Combine(root, "start"), DesktopFolder = Path.Combine(root, "desktop") };
        Put(Source, "Freshet.exe", "1");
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
        Write(Run, "Freshet", "\"C:\\old\\Freshet.exe\" --minimized");
        Write(@"Software\Classes\.torrent\OpenWithProgids", "Other.App", "");
        installation.Install(Source, All, "1.0.0");
        Assert.Equal(All, installation.Current);
        Assert.True(File.Exists(Path.Combine(Target, "Assets", "a.png")));
        Assert.True(File.Exists(Path.Combine(root, "start", "Freshet.lnk")) && File.Exists(Path.Combine(root, "desktop", "Freshet.lnk")));
        Assert.Equal($"\"{App}\" --open \"%1\"", Read(@"Software\Classes\Freshet.Magnet\shell\open\command"));
        Assert.Equal($"\"{App}\" --minimized", Read(Run, "Freshet"));

        File.Delete(Path.Combine(Source, "old", "gone.dll"));
        Put(Source, "Freshet.exe", "2");
        Put(Target, "mine.txt", "kept");
        installation.Install(Source, All with { Desktop = false }, "1.1.0");
        Assert.Equal("2", File.ReadAllText(App));
        Assert.False(Directory.Exists(Path.Combine(Target, "old")));
        Assert.False(File.Exists(Path.Combine(root, "desktop", "Freshet.lnk")));

        installation.Uninstall();
        Assert.Null(installation.Current);
        Assert.Equal(["mine.txt"], Directory.EnumerateFileSystemEntries(Target).Select(f => Path.GetFileName(f)!));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "start")));
        Assert.Null(Read(Run, "Freshet"));
        using var classes = key.OpenSubKey(@"Software\Classes")!;
        Assert.Equal([".torrent"], classes.GetSubKeyNames());
        using var types = key.OpenSubKey(@"Software\Classes\.torrent\OpenWithProgids")!;
        Assert.Equal(["Other.App"], types.GetValueNames());
        using var own = key.OpenSubKey(@"Software\Freshet");
        Assert.Null(own);
    }

    [Fact]
    public void Starting_with_windows_is_left_off_and_another_copy_keeps_its_links()
    {
        installation.Install(Source, All, "1.0.0");
        Assert.Null(Read(Run, "Freshet"));
        WindowsIntegration.RegisterHandlers(key, @"C:\portable\Freshet.exe");
        installation.Uninstall();
        Assert.StartsWith(@"""C:\portable\Freshet.exe""", Read(@"Software\Classes\Freshet.Torrent\shell\open\command"));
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

    /// <summary>What setup 0.5.0 left, when the app was called WinTorrent.</summary>
    string InstallFormer(string publisher = "WinTorrent contributors")
    {
        const string uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\WinTorrent";
        var folder = Path.Combine(root, "WinTorrent");
        var program = Path.Combine(folder, "WinTorrent.exe");
        Put(folder, "WinTorrent.exe", "old");
        Put(folder, "installed-files.txt", "WinTorrent.exe");
        Put(Path.Combine(root, "start"), "WinTorrent.lnk", "");
        Write(uninstall, "InstallLocation", folder);
        Write(uninstall, "Publisher", publisher);
        using (var sub = key.OpenSubKey(uninstall, true)!)
            foreach (var name in (string[])["StartMenu", "Links"])
                sub.SetValue(name, 1);
        Write(@"Software\Classes\WinTorrent.Torrent\shell\open\command", null, $"\"{program}\" --open \"%1\"");
        Write(@"Software\Classes\WinTorrent.Magnet\shell\open\command", null, $"\"{program}\" --open \"%1\"");
        Write(@"Software\Classes\.torrent\OpenWithProgids", "WinTorrent.Torrent", "");
        Write(@"Software\WinTorrent\Capabilities", "ApplicationName", "WinTorrent");
        Write(@"Software\RegisteredApplications", "WinTorrent", @"Software\WinTorrent\Capabilities");
        Write(Run, "WinTorrent", $"\"{program}\" --minimized");
        return folder;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replaces_the_app_under_its_former_name(bool sameFolder)
    {
        var former = InstallFormer();
        var options = installation.Earlier!;
        Assert.Equal(new(Path.Combine(root, "Freshet"), true, false, true), options);
        if (sameFolder)
            options = options with { Folder = former };
        installation.Install(Source, options, "0.6.0");

        var program = Path.Combine(options.Folder, "Freshet.exe");
        Assert.Equal(options, installation.Current);
        Assert.True(File.Exists(program));
        Assert.Equal(sameFolder, Directory.Exists(former));
        Assert.False(File.Exists(Path.Combine(former, "WinTorrent.exe")));
        Assert.Equal(["Freshet.lnk"], Directory.EnumerateFiles(Path.Combine(root, "start")).Select(f => Path.GetFileName(f)!));
        Assert.Null(Read(Run, "WinTorrent"));
        Assert.Equal($"\"{program}\" --minimized", Read(Run, "Freshet"));
        Assert.True(WindowsIntegration.HandlesLinks(key, program));
        Assert.DoesNotContain("WinTorrent", AllKeys(key), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Every key and value name below a key.</summary>
    static string AllKeys(RegistryKey parent) => string.Join('\n', parent.GetValueNames().Concat(parent.GetSubKeyNames().Select(n =>
    {
        using var sub = parent.OpenSubKey(n)!;
        return n + "\n" + AllKeys(sub);
    })));

    [Fact]
    public void Leaves_another_app_of_the_former_name_alone()
    {
        var other = InstallFormer("Somebody else");
        Assert.Null(installation.Earlier);
        installation.Install(Source, All with { Links = false }, "0.6.0");
        Assert.True(File.Exists(Path.Combine(other, "WinTorrent.exe")));
        Assert.NotNull(Read(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\WinTorrent", "InstallLocation"));
    }

    [Fact]
    public void A_copy_that_was_not_installed_takes_over_start_and_links()
    {
        InstallFormer();
        FormerName.TakeOverRegistration(key, @"C:\portable\Freshet.exe");
        Assert.Null(Read(Run, "WinTorrent"));
        Assert.Equal("\"C:\\portable\\Freshet.exe\" --minimized", Read(Run, "Freshet"));
        Assert.True(WindowsIntegration.HandlesLinks(key, @"C:\portable\Freshet.exe"));
        Assert.Null(Read(@"Software\RegisteredApplications", "WinTorrent"));
    }

    [Fact]
    public void Data_moves_to_the_new_name_once_and_not_under_a_running_app()
    {
        var (from, to) = (Path.Combine(root, "WinTorrent"), Path.Combine(root, "Freshet"));
        Put(from, "settings.json", "mine");
        Assert.False(FormerName.MoveData(from, to)); // of another app
        Directory.CreateDirectory(Path.Combine(from, "engine"));
        using (new Mutex(true, @"Local\" + FormerName.InstanceId("WinTorrent", from)))
            Assert.Throws<IOException>(() => FormerName.MoveData(from, to));
        Assert.True(FormerName.MoveData(from, to));
        Assert.False(Directory.Exists(from));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(to, "settings.json")));

        Put(from, "settings.json", "later");
        Directory.CreateDirectory(Path.Combine(from, "engine"));
        Assert.False(FormerName.MoveData(from, to));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(to, "settings.json")));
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
        Put(Target, "Freshet.exe", "somebody else's");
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
