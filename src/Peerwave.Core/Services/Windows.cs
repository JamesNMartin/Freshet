using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Peerwave.Core.Services;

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
    internal const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string AppName = "Peerwave";
    const string ProgId = "Peerwave.Torrent";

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
                key.SetValue(AppName, StartCommand(Executable));
            else
                key.DeleteValue(AppName, throwOnMissingValue: false);
        }
    }

    internal static string StartCommand(string program) => $"\"{program}\" --minimized";

    /// <summary>What a link or file name contains can never act as an option after --open.</summary>
    static string OpenCommand(string program) => $"\"{program}\" --open \"%1\"";

    /// <summary>Offers this app for .torrent files and magnet links, then opens the page where the user chooses it.</summary>
    public static void RegisterHandlers()
    {
        RegisterHandlers(Registry.CurrentUser, Executable);
        ChooseDefaults();
    }

    public static void ChooseDefaults()
        => Process.Start(new ProcessStartInfo("ms-settings:defaultapps?registeredAppUser=" + AppName) { UseShellExecute = true })?.Dispose();

    /// <summary>Makes Windows list the app for .torrent files and magnet links. Which app opens them stays the user's choice.</summary>
    internal static void RegisterHandlers(RegistryKey user, string program)
    {
        var command = OpenCommand(program);
        void Set(string path, string? name, string value)
        {
            using var key = user.CreateSubKey(path);
            key.SetValue(name, value);
        }

        Set($@"Software\Classes\{ProgId}", null, "Torrent file");
        Set($@"Software\Classes\{ProgId}\DefaultIcon", null, $"\"{program}\",0");
        Set($@"Software\Classes\{ProgId}\shell\open\command", null, command);
        Set(@"Software\Classes\.torrent\OpenWithProgids", ProgId, "");
        Set(@"Software\Classes\Peerwave.Magnet", null, "Magnet link");
        Set(@"Software\Classes\Peerwave.Magnet", "URL Protocol", "");
        Set(@"Software\Classes\Peerwave.Magnet\shell\open\command", null, command);
        Set(@"Software\Peerwave\Capabilities", "ApplicationName", AppName);
        Set(@"Software\Peerwave\Capabilities", "ApplicationDescription", "Downloads torrents through a built-in VPN tunnel");
        Set(@"Software\Peerwave\Capabilities\FileAssociations", ".torrent", ProgId);
        Set(@"Software\Peerwave\Capabilities\UrlAssociations", "magnet", "Peerwave.Magnet");
        Set(@"Software\RegisteredApplications", AppName, @"Software\Peerwave\Capabilities");
        SHChangeNotify(0x08000000, 0, 0, 0);
    }

    internal static bool HandlesLinks(RegistryKey user, string program, string app = AppName)
    {
        using var command = user.OpenSubKey($@"Software\Classes\{app}.Torrent\shell\open\command");
        return command?.GetValue(null) is string text && text.StartsWith($"\"{program}\"", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Takes back what <see cref="RegisterHandlers()"/> did, unless another copy of the app has registered itself since.</summary>
    internal static void UnregisterHandlers(RegistryKey user, string program, string app = AppName)
    {
        if (!HandlesLinks(user, program, app))
            return;
        user.DeleteSubKeyTree($@"Software\Classes\{app}.Torrent", false);
        user.DeleteSubKeyTree($@"Software\Classes\{app}.Magnet", false);
        using (var types = user.OpenSubKey(@"Software\Classes\.torrent\OpenWithProgids", true))
            types?.DeleteValue(app + ".Torrent", false);
        using (var applications = user.OpenSubKey(@"Software\RegisteredApplications", true))
            applications?.DeleteValue(app, false);
        user.DeleteSubKeyTree($@"Software\{app}\Capabilities", false);
        bool empty;
        using (var own = user.OpenSubKey($@"Software\{app}"))
            empty = own is { SubKeyCount: 0, ValueCount: 0 };
        if (empty)
            user.DeleteSubKey($@"Software\{app}", false);
        SHChangeNotify(0x08000000, 0, 0, 0);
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
