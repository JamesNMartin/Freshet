using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Windows.Storage.Pickers;

namespace Peerwave.App;

/// <summary>Small conveniences around the shell.</summary>
public static partial class Interop
{
    [LibraryImport("user32.dll")] private static partial uint GetDpiForWindow(nint hwnd);
    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)] private static partial int MessageBox(nint owner, string text, string title, uint type);

    /// <summary>For before there is a window.</summary>
    public static void Tell(string text) => _ = MessageBox(0, text, "Peerwave", 0x30);

    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(nint hwnd);

    public static double Scale(nint hwnd) => GetDpiForWindow(hwnd) / 96.0;
    public static void BringToFront(nint hwnd) => SetForegroundWindow(hwnd);

    public static async Task<IReadOnlyList<string>> PickFilesAsync(MainWindow window, params string[] types)
    {
        var picker = new FileOpenPicker(window.AppWindow.Id);
        foreach (var type in types)
            picker.FileTypeFilter.Add(type);
        return [.. (await picker.PickMultipleFilesAsync()).Select(f => f.Path)];
    }

    public static async Task<string?> PickFileAsync(MainWindow window, params string[] types)
    {
        var picker = new FileOpenPicker(window.AppWindow.Id);
        foreach (var type in types)
            picker.FileTypeFilter.Add(type);
        return (await picker.PickSingleFileAsync())?.Path;
    }

    public static async Task<string?> PickFolderAsync(MainWindow window) => (await new FolderPicker(window.AppWindow.Id).PickSingleFolderAsync())?.Path;

    public static async Task<string?> PickSaveAsync(MainWindow window, string name, string description, string extension)
    {
        var picker = new FileSavePicker(window.AppWindow.Id) { SuggestedFileName = string.Concat(name.Split(Path.GetInvalidFileNameChars())), DefaultFileExtension = extension };
        picker.FileTypeChoices.Add(description, [extension]);
        return (await picker.PickSaveFileAsync())?.Path;
    }

    /// <summary>Opens the folder with the item selected, or the nearest folder that exists.</summary>
    public static void Reveal(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{path}\"" })?.Dispose();
            return;
        }
        for (var folder = Path.GetDirectoryName(path); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            if (!Directory.Exists(folder))
                continue;
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })?.Dispose();
            return;
        }
    }

    static readonly HashSet<string> Programs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".scr", ".bat", ".cmd", ".ps1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msi", ".msp", ".hta", ".lnk", ".url", ".reg", ".cpl", ".pif", ".jar", ".appx", ".msix", ".iso", ".img", ".vhd", ".vhdx", ".chm", ".scf", ".library-ms",
    };

    /// <summary>Downloaded programs are shown in their folder instead of being run by a double-click.</summary>
    public static void OpenContent(string path)
    {
        if (Directory.Exists(path) || (File.Exists(path) && !Programs.Contains(Path.GetExtension(path))))
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        else
            Reveal(path);
    }

    /// <summary>Opens a page in the user's browser, which does not use the tunnel.</summary>
    public static void OpenWeb(string address)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            Process.Start(new ProcessStartInfo(uri!.AbsoluteUri) { UseShellExecute = true })?.Dispose();
    }
}
