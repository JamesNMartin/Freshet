using Microsoft.Win32;
using Peerwave.Core.Services;
using Xunit;

namespace Peerwave.Tests;

/// <summary>Installs a few small files with a registry key and folders of its own, so nothing on this computer changes.</summary>
public sealed class InstallationTests : IDisposable
{
    const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    readonly string root = Directory.CreateTempSubdirectory("wt-install").FullName;
    readonly string keyName = $@"Software\Peerwave-Tests-{Guid.NewGuid():N}";
    readonly RegistryKey key;
    readonly Installation installation;
    string Source => Path.Combine(root, "source");
    string Target => Path.Combine(root, "target [1]");
    string App => Path.Combine(Target, "Peerwave.exe");
    InstallOptions All => new(Target, true, true, true);

    public InstallationTests()
    {
        key = Registry.CurrentUser.CreateSubKey(keyName);
        installation = new() { User = key, StartMenuFolder = Path.Combine(root, "start"), DesktopFolder = Path.Combine(root, "desktop") };
        Put(Source, "Peerwave.exe", "1");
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
        Write(Run, "Peerwave", "\"C:\\old\\Peerwave.exe\" --minimized");
        Write(@"Software\Classes\.torrent\OpenWithProgids", "Other.App", "");
        installation.Install(Source, All, "1.0.0");
        Assert.Equal(All, installation.Current);
        Assert.True(File.Exists(Path.Combine(Target, "Assets", "a.png")));
        Assert.True(File.Exists(Path.Combine(root, "start", "Peerwave Torrent Client.lnk")) && File.Exists(Path.Combine(root, "desktop", "Peerwave.lnk")));
        Assert.Equal($"\"{App}\" --open \"%1\"", Read(@"Software\Classes\Peerwave.Magnet\shell\open\command"));
        Assert.Equal($"\"{App}\" --minimized", Read(Run, "Peerwave"));

        File.Delete(Path.Combine(Source, "old", "gone.dll"));
        Put(Source, "Peerwave.exe", "2");
        Put(Target, "mine.txt", "kept");
        Put(Path.Combine(root, "start"), "Peerwave.lnk", ""); // as the first version of this name had it
        installation.Install(Source, All with { Desktop = false }, "1.1.0");
        Assert.Equal("2", File.ReadAllText(App));
        Assert.False(Directory.Exists(Path.Combine(Target, "old")));
        Assert.False(File.Exists(Path.Combine(root, "desktop", "Peerwave.lnk")));
        Assert.Equal(["Peerwave Torrent Client.lnk"], Directory.EnumerateFiles(Path.Combine(root, "start")).Select(f => Path.GetFileName(f)!));

        installation.Uninstall();
        Assert.Null(installation.Current);
        Assert.Equal(["mine.txt"], Directory.EnumerateFileSystemEntries(Target).Select(f => Path.GetFileName(f)!));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "start")));
        Assert.Null(Read(Run, "Peerwave"));
        using var classes = key.OpenSubKey(@"Software\Classes")!;
        Assert.Equal([".torrent"], classes.GetSubKeyNames());
        using var types = key.OpenSubKey(@"Software\Classes\.torrent\OpenWithProgids")!;
        Assert.Equal(["Other.App"], types.GetValueNames());
        using var own = key.OpenSubKey(@"Software\Peerwave");
        Assert.Null(own);
    }

    [Fact]
    public void Starting_with_windows_is_left_off_and_another_copy_keeps_its_links()
    {
        installation.Install(Source, All, "1.0.0");
        Assert.Null(Read(Run, "Peerwave"));
        WindowsIntegration.RegisterHandlers(key, @"C:\portable\Peerwave.exe");
        installation.Uninstall();
        Assert.StartsWith(@"""C:\portable\Peerwave.exe""", Read(@"Software\Classes\Peerwave.Torrent\shell\open\command"));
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

    /// <summary>What a setup left when the app had a former name.</summary>
    string InstallFormer(string name, string? publisher = null)
    {
        var uninstall = $@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{name}";
        var folder = Path.Combine(root, name);
        var program = Path.Combine(folder, name + ".exe");
        Put(folder, name + ".exe", "old");
        Put(folder, "installed-files.txt", name + ".exe");
        Put(Path.Combine(root, "start"), name + ".lnk", "");
        Write(uninstall, "InstallLocation", folder);
        Write(uninstall, "Publisher", publisher ?? name + " contributors");
        using (var sub = key.OpenSubKey(uninstall, true)!)
            foreach (var option in (string[])["StartMenu", "Links"])
                sub.SetValue(option, 1);
        Write($@"Software\Classes\{name}.Torrent\shell\open\command", null, $"\"{program}\" --open \"%1\"");
        Write($@"Software\Classes\{name}.Magnet\shell\open\command", null, $"\"{program}\" --open \"%1\"");
        Write(@"Software\Classes\.torrent\OpenWithProgids", name + ".Torrent", "");
        Write($@"Software\{name}\Capabilities", "ApplicationName", name);
        Write(@"Software\RegisteredApplications", name, $@"Software\{name}\Capabilities");
        Write(Run, name, $"\"{program}\" --minimized");
        return folder;
    }

    [Theory]
    [InlineData("WinTorrent", false)]
    [InlineData("WinTorrent", true)]
    [InlineData("Freshet", false)]
    [InlineData("Freshet", true)]
    public void Replaces_the_app_under_its_former_name(string name, bool sameFolder)
    {
        var former = InstallFormer(name);
        Assert.Equal(name, installation.EarlierName);
        var options = installation.Earlier!;
        Assert.Equal(new(Path.Combine(root, "Peerwave"), true, false, true), options);
        if (sameFolder)
            options = options with { Folder = former };
        installation.Install(Source, options, "0.6.0");

        var program = Path.Combine(options.Folder, "Peerwave.exe");
        Assert.Equal(options, installation.Current);
        Assert.True(File.Exists(program));
        Assert.Equal(sameFolder, Directory.Exists(former));
        Assert.False(File.Exists(Path.Combine(former, name + ".exe")));
        Assert.Equal(["Peerwave Torrent Client.lnk"], Directory.EnumerateFiles(Path.Combine(root, "start")).Select(f => Path.GetFileName(f)!));
        Assert.Null(Read(Run, name));
        Assert.Equal($"\"{program}\" --minimized", Read(Run, "Peerwave"));
        Assert.True(WindowsIntegration.HandlesLinks(key, program));
        Assert.DoesNotContain(name, AllKeys(key), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Every key and value name below a key.</summary>
    static string AllKeys(RegistryKey parent) => string.Join('\n', parent.GetValueNames().Concat(parent.GetSubKeyNames().Select(n =>
    {
        using var sub = parent.OpenSubKey(n)!;
        return n + "\n" + AllKeys(sub);
    })));

    [Fact]
    public void Replaces_both_former_names_at_once()
    {
        var folders = (string[])[InstallFormer("WinTorrent"), InstallFormer("Freshet")];
        Assert.Equal("Freshet", installation.EarlierName);
        installation.Install(Source, All, "0.8.0");
        Assert.All(folders, f => Assert.False(Directory.Exists(f)));
        Assert.Equal($"\"{App}\" --minimized", Read(Run, "Peerwave"));
        Assert.All(FormerName.All, n => Assert.DoesNotContain(n, AllKeys(key), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Does_not_mistake_another_app_of_the_same_name_for_an_earlier_version()
    {
        var other = InstallFormer("Peerwave", "Somebody else");
        Assert.Null(installation.Earlier);
        Assert.Throws<IOException>(installation.Uninstall);
        Assert.True(File.Exists(Path.Combine(other, "Peerwave.exe")));
    }

    [Fact]
    public void Shortcuts_can_be_found_by_what_the_app_does()
    {
        installation.Install(Source, All, "1.0.0");
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
        foreach (var (folder, name) in ((string, string)[])[("start", "Peerwave Torrent Client.lnk"), ("desktop", "Peerwave.lnk")])
        {
            var link = shell.NameSpace(Path.Combine(root, folder)).ParseName(name);
            Assert.Equal(["torrent", "magnet", "download"], (string[])link.ExtendedProperty("System.Keywords"));
        }
    }

    [Fact]
    public void Leaves_another_app_of_the_former_name_alone()
    {
        var other = InstallFormer("WinTorrent", "Somebody else");
        Assert.Null(installation.Earlier);
        installation.Install(Source, All with { Links = false }, "0.6.0");
        Assert.True(File.Exists(Path.Combine(other, "WinTorrent.exe")));
        Assert.NotNull(Read(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\WinTorrent", "InstallLocation"));
    }

    [Theory]
    [InlineData("WinTorrent")]
    [InlineData("Freshet")]
    public void A_copy_that_was_not_installed_takes_over_start_and_links(string name)
    {
        InstallFormer(name);
        FormerName.TakeOverRegistration(key, @"C:\portable\Peerwave.exe");
        Assert.Null(Read(Run, name));
        Assert.Equal("\"C:\\portable\\Peerwave.exe\" --minimized", Read(Run, "Peerwave"));
        Assert.True(WindowsIntegration.HandlesLinks(key, @"C:\portable\Peerwave.exe"));
        Assert.Null(Read(@"Software\RegisteredApplications", name));
    }

    [Theory]
    [InlineData("WinTorrent")]
    [InlineData("Freshet")]
    public void Data_moves_to_the_new_name_once_and_not_under_a_running_app(string name)
    {
        var (from, to) = (Path.Combine(root, name), Path.Combine(root, "Peerwave"));
        Put(from, "settings.json", "mine");
        Assert.False(FormerName.MoveData(to)); // of another app
        Directory.CreateDirectory(Path.Combine(from, "engine"));
        using (new Mutex(true, @"Local\" + FormerName.InstanceId(name, from)))
            Assert.Throws<IOException>(() => FormerName.MoveData(to));
        Assert.True(FormerName.MoveData(to));
        Assert.False(Directory.Exists(from));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(to, "settings.json")));

        Put(from, "settings.json", "later");
        Directory.CreateDirectory(Path.Combine(from, "engine"));
        Assert.False(FormerName.MoveData(to));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(to, "settings.json")));
    }

    [Fact]
    public void Data_of_the_latest_former_name_moves_unless_another_app_has_the_folder()
    {
        var to = Path.Combine(root, "Peerwave");
        foreach (var name in FormerName.All)
        {
            Put(Path.Combine(root, name), "settings.json", name);
            Directory.CreateDirectory(Path.Combine(root, name, "engine"));
        }
        Put(to, "theirs.txt", "x");
        Assert.Throws<IOException>(() => FormerName.MoveData(to));
        Assert.False(FormerName.HasData(to));
        File.Delete(Path.Combine(to, "theirs.txt"));
        Assert.True(FormerName.MoveData(to)); // an empty folder is no obstacle
        Assert.Equal("Freshet", File.ReadAllText(Path.Combine(to, "settings.json")));
        Assert.True(Directory.Exists(Path.Combine(root, "WinTorrent")));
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
        Put(Target, "Peerwave.exe", "somebody else's");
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
