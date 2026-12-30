using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Win32;

namespace Peerwave.Core.Services;

public sealed record InstallOptions(string Folder, bool StartMenu = true, bool Desktop = false, bool Links = true);

/// <summary>
/// Installs the app for the current user, which needs no administrator, and removes it again. Everything it adds is
/// recorded, so that removing takes out no more than that. Settings and torrents are kept elsewhere and stay.
/// </summary>
public sealed class Installation
{
    public const string Program = "Peerwave.exe";
    const string Name = "Peerwave", Manifest = "installed-files.txt";
    /// <summary>The name in the Start menu. Its search goes by that, and the app's own name does not say what the app does.</summary>
    const string StartMenuName = Name + " Torrent Client";
    /// <summary>More words to find the shortcuts by, where Windows looks at them.</summary>
    static readonly string[] SearchWords = ["torrent", "magnet", "download"];
    const string UninstallKeys = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\", RunKey = WindowsIntegration.RunKey;

    /// <summary>Stands in for HKEY_CURRENT_USER in the tests.</summary>
    public RegistryKey User { get; init; } = Registry.CurrentUser;
    public string StartMenuFolder { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
    public string DesktopFolder { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", Name);

    /// <summary>The options of the installed version, or null when there is none.</summary>
    public InstallOptions? Current => Find(Name);

    /// <summary>What a setup should offer: the options of the installed version, also when that has the app's former name.</summary>
    public InstallOptions? Earlier => EarlierName is not { } name || Find(name) is not { } found ? null
        : name != Name && Path.GetFileName(found.Folder).Equals(name, StringComparison.OrdinalIgnoreCase) ? found with { Folder = Path.Combine(Path.GetDirectoryName(found.Folder)!, Name) } : found;

    /// <summary>The name that the installed version has, or null when there is none.</summary>
    public string? EarlierName => Names.FirstOrDefault(n => Find(n) is not null);

    /// <summary>The current name, then the former ones.</summary>
    static IEnumerable<string> Names => FormerName.All.Prepend(Name);

    InstallOptions? Find(string name)
    {
        using var key = User.OpenSubKey(UninstallKeys + name);
        if (key?.GetValue("InstallLocation") is not string { Length: > 0 } folder || key.GetValue("Publisher") as string != FormerName.Publisher(name))
            return null;
        folder = Path.TrimEndingDirectorySeparator(folder);
        return new(folder, key.GetValue("StartMenu") is 1, key.GetValue("Desktop") is 1, key.GetValue("Links") is 1 || WindowsIntegration.HandlesLinks(User, Path.Combine(folder, name + ".exe"), name));
    }

    /// <summary>Copies the app and registers it. Installing over an earlier version updates it.</summary>
    public void Install(string source, InstallOptions options, string version, IProgress<double>? progress = null)
    {
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var target = CheckFolder(source, options.Folder);
        var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(source, f)).Where(f => f != Manifest).ToList();
        if (!files.Contains(Program, StringComparer.OrdinalIgnoreCase))
            throw new FileNotFoundException($"{Program} is missing from the setup files.");
        ThrowIfRunning(target);

        // An earlier version in another folder goes, or nothing would ever remove it.
        var earlier = Names.Select(n => (Name: n, Options: Find(n))).Where(e => e.Options is not null).ToList();
        foreach (var (_, found) in earlier)
            ThrowIfRunning(found!.Folder);
        foreach (var (name, found) in earlier)
        {
            Unregister(found!, name);
            if (!Same(found!.Folder, target))
                DeleteFiles(found.Folder, ReadManifest(found.Folder));
        }

        Directory.CreateDirectory(target);
        var old = ReadManifest(target);
        // Written first: an installation that breaks off can still be repaired or removed.
        File.WriteAllLines(Path.Combine(target, Manifest), files.Union(old, StringComparer.OrdinalIgnoreCase));
        long size = 0;
        for (var i = 0; i < files.Count; i++)
        {
            var to = Path.Combine(target, files[i]);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(Path.Combine(source, files[i]), to, true);
            size += new FileInfo(to).Length;
            progress?.Report((i + 1.0) / files.Count);
        }
        DeleteFiles(target, [.. old.Except(files, StringComparer.OrdinalIgnoreCase)], manifest: false);
        File.WriteAllLines(Path.Combine(target, Manifest), files);
        Register(options with { Folder = target }, version, size);
    }

    /// <summary>Removes the registration and the files. When this process is one of the files, a helper deletes them after it ends.</summary>
    public void Uninstall()
    {
        var options = Current ?? throw new IOException("Peerwave is not installed for this user.");
        ThrowIfRunning(options.Folder);
        var files = ReadManifest(options.Folder);
        Unregister(options, Name);
        using (var run = User.OpenSubKey(RunKey, true))
            if (run?.GetValue(Name) is string command && command.Contains(Path.Combine(options.Folder, Program), StringComparison.OrdinalIgnoreCase))
                run.DeleteValue(Name, false);
        if (Path.GetDirectoryName(Environment.ProcessPath) is { } here && Same(here, options.Folder))
            DeleteAfterExit(options.Folder, files);
        else
            DeleteFiles(options.Folder, files);
    }

    /// <summary>Stops when another copy of the app runs, installed or not. It would share its settings with the new one.</summary>
    public static void ThrowIfAnotherRuns()
    {
        if (Others().FirstOrDefault() is { } file)
            throw new IOException(RunningText(Path.GetFileNameWithoutExtension(file)));
    }

    static IEnumerable<string> Others() => Names.SelectMany(Others).Where(FormerName.IsOurs);

    static IEnumerable<string> Others(string name)
    {
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                string? file = null;
                try
                {
                    if (process.Id != Environment.ProcessId)
                        file = process.MainModule?.FileName;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
                {
                    // Of another user, or just ended.
                }
                if (file is not null)
                    yield return file;
            }
        }
    }

    static void ThrowIfRunning(string folder)
    {
        if (Others().FirstOrDefault(f => Inside(folder, f)) is { } file)
            throw new IOException(RunningText(Path.GetFileNameWithoutExtension(file)));
    }

    public static string RunningText(string name) => $"{name} is running. Right-click its icon in the notification area, choose Exit, then try again.";

    static string CheckFolder(string source, string folder)
    {
        if (!Path.IsPathFullyQualified(folder))
            throw new IOException("Enter the full path of a folder.");
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Path.GetPathRoot(target) is { } root && Same(root, target))
            throw new IOException("Choose a folder, not a whole drive.");
        if (Same(source, target) || Inside(source, target) || Inside(target, source))
            throw new IOException("Peerwave cannot be installed into the folder it runs from.");
        // Files of the same name that belong to something else would be overwritten, and later removed.
        if (Directory.Exists(target) && !File.Exists(Path.Combine(target, Manifest)) && Directory.EnumerateFileSystemEntries(target).Any())
            throw new IOException($"The folder {target} has other files in it. Choose an empty or a new one.");
        return target;
    }

    static bool Same(string a, string b) => Path.TrimEndingDirectorySeparator(a).Equals(Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);
    static bool Inside(string folder, string path) => path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    // ---- Files ------------------------------------------------------------------------------------------------

    /// <summary>The installed files. A damaged list must not lead to files elsewhere.</summary>
    static List<string> ReadManifest(string folder)
    {
        var list = Path.Combine(folder, Manifest);
        return !File.Exists(list) ? [] : [.. File.ReadAllLines(list).Where(f => f.Length > 0 && !Path.IsPathRooted(f) && Inside(folder, Path.GetFullPath(Path.Combine(folder, f))))];
    }

    /// <summary>The folders of the files, the deepest first.</summary>
    static List<string> FoldersOf(IEnumerable<string> files)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
            for (var folder = Path.GetDirectoryName(file); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
                folders.Add(folder);
        return [.. folders.OrderByDescending(f => f.Length), "."];
    }

    /// <summary>Deletes the listed files, and folders only when nothing else is in them.</summary>
    static void DeleteFiles(string folder, List<string> files, bool manifest = true)
    {
        foreach (var file in manifest ? files.Append(Manifest) : files)
            if (File.Exists(Path.Combine(folder, file)))
                File.Delete(Path.Combine(folder, file));
        foreach (var path in FoldersOf(files).Select(f => Path.GetFullPath(Path.Combine(folder, f))))
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path);
    }

    /// <summary>A running program cannot delete its own file, so PowerShell, which every Windows has, waits for its end. The window may stay open for as long as the user likes.</summary>
    static void DeleteAfterExit(string folder, List<string> files)
    {
        const string script = """
            $ErrorActionPreference = 'SilentlyContinue'
            Wait-Process -Id $env:WT_PROCESS
            $files = @(Get-Content -LiteralPath $env:WT_FILES -Encoding UTF8 | ForEach-Object { Join-Path $env:WT_FOLDER $_ })
            for ($i = 0; $i -lt 30 -and $files.Count; $i++) {
              foreach ($f in $files) { Remove-Item -LiteralPath $f -Force }
              $files = @($files | Where-Object { Test-Path -LiteralPath $_ })
              if ($files.Count) { Start-Sleep -Milliseconds 500 }
            }
            foreach ($d in Get-Content -LiteralPath $env:WT_FOLDERS -Encoding UTF8) { try { [IO.Directory]::Delete([IO.Path]::GetFullPath((Join-Path $env:WT_FOLDER $d))) } catch { } }
            Remove-Item -LiteralPath $env:WT_FILES, $env:WT_FOLDERS -Force
            """;
        var (fileList, folderList) = (Path.GetTempFileName(), Path.GetTempFileName());
        File.WriteAllLines(fileList, files.Append(Manifest), Encoding.UTF8);
        File.WriteAllLines(folderList, FoldersOf(files), Encoding.UTF8);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath(),
            Environment = { ["WT_PROCESS"] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture), ["WT_FOLDER"] = folder, ["WT_FILES"] = fileList, ["WT_FOLDERS"] = folderList },
        };
        foreach (var argument in (string[])["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))])
            start.ArgumentList.Add(argument);
        Process.Start(start)?.Dispose();
    }

    // ---- What Windows knows of the app ------------------------------------------------------------------------

    void Register(InstallOptions options, string version, long size)
    {
        var program = Path.Combine(options.Folder, Program);
        using (var key = User.CreateSubKey(UninstallKeys + Name))
        {
            foreach (var (name, value) in ((string, string)[])[("DisplayName", Name), ("DisplayVersion", version), ("DisplayIcon", program), ("InstallLocation", options.Folder), ("Publisher", FormerName.Publisher(Name)),
                ("UninstallString", $"\"{program}\" --uninstall"), ("QuietUninstallString", $"\"{program}\" --uninstall --silent")])
                key.SetValue(name, value);
            foreach (var (name, on) in ((string, bool)[])[("StartMenu", options.StartMenu), ("Desktop", options.Desktop), ("Links", options.Links), ("NoModify", true), ("NoRepair", true)])
                key.SetValue(name, on ? 1 : 0);
            key.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, size / 1024));
        }
        if (options.StartMenu)
            Shortcut(StartMenuFolder, StartMenuName, program);
        if (options.Desktop)
            Shortcut(DesktopFolder, Name, program);
        if (options.Links)
            WindowsIntegration.RegisterHandlers(User, program);
        FormerName.TakeOverStart(User, program);
        // Someone who had the app start with Windows from another folder now wants this copy.
        using var run = User.OpenSubKey(RunKey, true);
        if (run?.GetValue(Name) is string)
            run.SetValue(Name, WindowsIntegration.StartCommand(program));
    }

    void Unregister(InstallOptions options, string name)
    {
        // Earlier versions had the plain name in the Start menu too.
        var shortcuts = new List<string>();
        if (options.StartMenu)
            shortcuts.AddRange([Path.Combine(StartMenuFolder, name + ".lnk"), Path.Combine(StartMenuFolder, StartMenuName + ".lnk")]);
        if (options.Desktop)
            shortcuts.Add(Path.Combine(DesktopFolder, name + ".lnk"));
        foreach (var shortcut in shortcuts.Where(File.Exists))
            File.Delete(shortcut);
        // Also when they were set up later, on the settings page.
        WindowsIntegration.UnregisterHandlers(User, Path.Combine(options.Folder, name + ".exe"), name);
        User.DeleteSubKeyTree(UninstallKeys + name, false);
    }

    static void Shortcut(string folder, string name, string program)
    {
        Directory.CreateDirectory(folder);
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
        var file = Path.Combine(folder, name + ".lnk");
        var link = shell.CreateShortcut(file);
        link.TargetPath = program;
        link.WorkingDirectory = Path.GetDirectoryName(program);
        link.Save();
        try
        {
            ShortcutKeywords.Set(file, SearchWords);
        }
        catch (Exception)
        {
            // The shortcut works without them.
        }
    }
}
