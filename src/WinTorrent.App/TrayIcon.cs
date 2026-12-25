using System.Runtime.InteropServices;

namespace WinTorrent.App;

/// <summary>The notification area icon, its menu and its messages. It receives its events through the main window.</summary>
public sealed partial class TrayIcon : IDisposable
{
    const uint Callback = 0x8001;
    const int Remove = 2, Modify = 1, Add = 0;
    readonly nint window;
    readonly nint icon;
    readonly SubclassProc proc; // kept alive for as long as Windows may call it
    readonly uint taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    string tip = "WinTorrent";
    bool shown;

    public event Action? Opened;
    public event Action? MessageClicked;
    public Func<IReadOnlyList<(string Text, Action? Run)>>? Menu { get; set; }

    public TrayIcon(nint window, string iconPath)
    {
        this.window = window;
        icon = LoadImageW(0, iconPath, 1, GetSystemMetrics(49), GetSystemMetrics(50), 0x10);
        proc = OnMessage;
        SetWindowSubclass(window, proc, 1, 0);
    }

    unsafe Data Create(uint flags)
    {
        var data = new Data { Size = (uint)sizeof(Data), Window = window, Id = 1, Flags = flags, CallbackMessage = Callback, Icon = icon };
        Copy(tip, data.Tip, 128);
        return data;
    }

    static unsafe void Copy(string text, char* target, int size) => text.AsSpan(0, Math.Min(text.Length, size - 1)).CopyTo(new Span<char>(target, size));

    public bool Visible
    {
        get => shown;
        set
        {
            if (value != shown)
                shown = Shell_NotifyIconW(value ? Add : Remove, Create(7)) ? value : shown;
        }
    }

    public string Tip
    {
        set
        {
            if (value == tip)
                return;
            tip = value;
            if (shown)
                Shell_NotifyIconW(Modify, Create(4));
        }
    }

    /// <summary>Windows 11 shows this as an ordinary notification.</summary>
    public unsafe void Notify(string title, string text, bool warning = false)
    {
        if (!shown)
            return;
        var data = Create(0x10);
        Copy(title, data.InfoTitle, 64);
        Copy(text, data.Info, 256);
        data.InfoFlags = warning ? 2u : 1u;
        Shell_NotifyIconW(Modify, data);
    }

    nint OnMessage(nint hwnd, uint message, nint wParam, nint lParam, nuint id, nint data)
    {
        if (message == taskbarCreated && shown) // Explorer restarted and forgot every icon
            Shell_NotifyIconW(Add, Create(7));
        if (message == Callback)
        {
            switch ((uint)(lParam & 0xFFFF))
            {
                case 0x202: Opened?.Invoke(); break;
                case 0x205: ShowMenu(); break;
                case 0x405: MessageClicked?.Invoke(); break;
            }
            return 0;
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    void ShowMenu()
    {
        if (Menu?.Invoke() is not { Count: > 0 } entries)
            return;
        var menu = CreatePopupMenu();
        for (var i = 0; i < entries.Count; i++)
            AppendMenuW(menu, entries[i].Text.Length == 0 ? 0x800u : entries[i].Run is null ? 1u : 0u, (nuint)(i + 1), entries[i].Text);
        GetCursorPos(out var point);
        SetForegroundWindow(window); // otherwise the menu stays open when the user clicks elsewhere
        var chosen = TrackPopupMenuEx(menu, 0x100 | 0x2, point.X, point.Y, window, 0);
        DestroyMenu(menu);
        if (chosen > 0)
            entries[chosen - 1].Run?.Invoke();
    }

    public void Dispose()
    {
        Visible = false;
        RemoveWindowSubclass(window, proc, 1);
        DestroyIcon(icon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    unsafe struct Data
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, CallbackMessage;
        public nint Icon;
        public fixed char Tip[128];
        public uint State, StateMask;
        public fixed char Info[256];
        public uint Version;
        public fixed char InfoTitle[64];
        public uint InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    struct Point { public int X, Y; }

    delegate nint SubclassProc(nint hwnd, uint message, nint wParam, nint lParam, nuint id, nint data);

    [LibraryImport("shell32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool Shell_NotifyIconW(int message, in Data data);
    [DllImport("comctl32.dll")] static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nint data);
    [DllImport("comctl32.dll")] static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [LibraryImport("comctl32.dll")] private static partial nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial nint LoadImageW(nint instance, string name, uint type, int width, int height, uint flags);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] private static partial uint RegisterWindowMessageW(string name);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AppendMenuW(nint menu, uint flags, nuint id, string text);
    [LibraryImport("user32.dll")] private static partial int GetSystemMetrics(int index);
    [LibraryImport("user32.dll")] private static partial nint CreatePopupMenu();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyMenu(nint menu);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyIcon(nint icon);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetCursorPos(out Point point);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(nint hwnd);
    [LibraryImport("user32.dll")] private static partial int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, nint parameters);
}
