using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace WinTorrent.Core.Services;

/// <summary>Asks Windows not to sleep while it is held. The request disappears with the process.</summary>
sealed partial class WakeLock : IDisposable
{
    const int SystemRequired = 1;
    SafeFileHandle? request;
    bool held;

    public void Set(bool value)
    {
        if (value == held)
            return;
        if (request is null)
        {
            var reason = Marshal.StringToHGlobalUni("Torrents are being transferred");
            try
            {
                request = PowerCreateRequest(new Reason { Flags = 1, Text = reason });
            }
            finally
            {
                Marshal.FreeHGlobal(reason);
            }
        }
        held = value ? PowerSetRequest(request, SystemRequired) : !PowerClearRequest(request, SystemRequired);
    }

    public void Dispose() => request?.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    struct Reason
    {
        public uint Version, Flags;
        public nint Text;
        public uint DetailId, StringCount;
        public nint Strings;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeFileHandle PowerCreateRequest(in Reason context);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PowerSetRequest(SafeFileHandle request, int type);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PowerClearRequest(SafeFileHandle request, int type);
}

public enum FinishAction { None, Exit, Sleep, Hibernate, ShutDown, Restart }

/// <summary>Per-user integration with Windows. Nothing here needs administrator rights.</summary>
public static partial class WindowsIntegration
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string AppName = "WinTorrent";
    const string ProgId = "WinTorrent.Torrent";

    static string Executable => Environment.ProcessPath!;

    public static bool StartsWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(AppName) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value)
                key.SetValue(AppName, $"\"{Executable}\" --minimized");
            else
                key.DeleteValue(AppName, throwOnMissingValue: false);
        }
    }

    /// <summary>Offers this app for .torrent files and magnet links. Windows asks the user which app to use.</summary>
    public static void RegisterHandlers()
    {
        var command = $"\"{Executable}\" \"%1\"";
        void Set(string path, string? name, string value)
        {
            using var key = Registry.CurrentUser.CreateSubKey(path);
            key.SetValue(name, value);
        }

        Set($@"Software\Classes\{ProgId}", null, "Torrent file");
        Set($@"Software\Classes\{ProgId}\DefaultIcon", null, $"\"{Executable}\",0");
        Set($@"Software\Classes\{ProgId}\shell\open\command", null, command);
        Set(@"Software\Classes\.torrent\OpenWithProgids", ProgId, "");
        Set(@"Software\Classes\WinTorrent.Magnet", null, "Magnet link");
        Set(@"Software\Classes\WinTorrent.Magnet", "URL Protocol", "");
        Set(@"Software\Classes\WinTorrent.Magnet\shell\open\command", null, command);
        Set(@"Software\WinTorrent\Capabilities", "ApplicationName", AppName);
        Set(@"Software\WinTorrent\Capabilities", "ApplicationDescription", "Downloads torrents through a built-in VPN tunnel");
        Set(@"Software\WinTorrent\Capabilities\FileAssociations", ".torrent", ProgId);
        Set(@"Software\WinTorrent\Capabilities\UrlAssociations", "magnet", "WinTorrent.Magnet");
        Set(@"Software\RegisteredApplications", AppName, @"Software\WinTorrent\Capabilities");
        SHChangeNotify(0x08000000, 0, 0, 0);
        Process.Start(new ProcessStartInfo("ms-settings:defaultapps?registeredAppUser=" + AppName) { UseShellExecute = true })?.Dispose();
    }

    public static void Perform(FinishAction action)
    {
        switch (action)
        {
            case FinishAction.Sleep:
                SetSuspendState(false, false, false);
                break;
            case FinishAction.Hibernate:
                SetSuspendState(true, false, false);
                break;
            case FinishAction.ShutDown or FinishAction.Restart:
                Process.Start(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), [action == FinishAction.Restart ? "/r" : "/s", "/t", "60", "/c", "All downloads have finished."])?.Dispose();
                break;
        }
    }

    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);

    [LibraryImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool SetSuspendState([MarshalAs(UnmanagedType.U1)] bool hibernate, [MarshalAs(UnmanagedType.U1)] bool force, [MarshalAs(UnmanagedType.U1)] bool noWake);
}
