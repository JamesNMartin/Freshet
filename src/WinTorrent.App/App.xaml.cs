using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinTorrent.Core;
using WinTorrent.Core.Services;

namespace WinTorrent.App;

public partial class App : Application
{
    public static AppHost Host { get; private set; } = null!;
    public static MainWindow Window { get; internal set; } = null!;
    public static new App Current => (App)Application.Current;

    /// <summary>What to do once every download has finished. Deliberately not saved.</summary>
    public static FinishAction WhenFinished { get; set; }

    static readonly Windows.UI.ViewManagement.AccessibilitySettings Contrast = new();
    SetupWindow? setup;
    bool closing;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            Log.Error($"Unexpected error: {e.Exception}");
            e.Handled = true; // a drawing problem must not end somebody's downloads
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error($"Background error: {e.Exception.InnerException?.Message}");
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (Program.SetupTask is { } task)
        {
            setup = new SetupWindow(task == "--uninstall");
            setup.Activate();
            return;
        }
        Host = new AppHost(Program.DataDirectory);
        ApplyAccent(Host.Settings.Accent);
        _ = new MainWindow();
        Host.ShutdownRequested += () => Window.DispatcherQueue.TryEnqueue(() => _ = ExitAsync());
        Host.Session.AllFinished += () => Window.DispatcherQueue.TryEnqueue(OnAllFinished);
        Program.Activated += sources => Window.DispatcherQueue.TryEnqueue(() =>
        {
            Window.ShowFromTray();
            _ = Window.OpenAsync(sources);
        });
        if (!Program.Minimized && !Host.Settings.StartMinimized)
            Window.Activate();
        _ = StartAsync();
    }

    /// <summary>Windows' controls read these colours once, when the first window is made. They use lighter shades on dark and darker ones on light.</summary>
    static void ApplyAccent(string text)
    {
        if (Contrast.HighContrast || text.Length != 7 || !uint.TryParse(text.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out var rgb))
            return;
        Windows.UI.Color Shade(double amount)
        {
            byte Mix(uint channel) => (byte)Math.Round(channel + ((amount > 0 ? 255 : 0) - channel) * Math.Abs(amount));
            return Windows.UI.Color.FromArgb(255, Mix(rgb >> 16 & 255), Mix(rgb >> 8 & 255), Mix(rgb & 255));
        }
        foreach (var (key, amount) in ((string, double)[])[("SystemAccentColor", 0), ("SystemAccentColorLight1", 0.25), ("SystemAccentColorLight2", 0.5), ("SystemAccentColorLight3", 0.7), ("SystemAccentColorDark1", -0.15), ("SystemAccentColorDark2", -0.35), ("SystemAccentColorDark3", -0.55)])
            Current.Resources[key] = Shade(amount);
    }

    static async Task StartAsync()
    {
        try
        {
            await Task.Run(Host.StartAsync);
            if (Program.Sources.Count > 0)
                await Window.OpenAsync(Program.Sources);
        }
        catch (Exception ex)
        {
            Log.Error($"Startup failed: {ex}");
            await Window.TellAsync("WinTorrent could not start properly", ex.Message);
        }
    }

    static void OnAllFinished()
    {
        var action = WhenFinished;
        WhenFinished = FinishAction.None;
        if (action == FinishAction.None)
            return;
        WindowsIntegration.Perform(action);
        if (action is FinishAction.Exit or FinishAction.ShutDown or FinishAction.Restart)
            _ = Current.ExitAsync();
    }

    public async Task ExitAsync()
    {
        if (closing)
            return;
        closing = true;
        Window.PrepareToClose();
        try
        {
            await Task.Run(async () => await Host.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(12));
        }
        catch (Exception ex)
        {
            Log.Error($"Closing did not finish cleanly: {ex.Message}");
        }
        Exit();
    }

    /// <summary>The app can use another theme than Windows does, so the brush is taken from the theme the window shows.</summary>
    public static Brush Brush(string key)
    {
        var theme = Contrast.HighContrast ? "HighContrast" : Window.Theme == ElementTheme.Light ? "Light" : "Default";
        return Search(Current.Resources) ?? (Brush)Current.Resources[key];

        Brush? Search(ResourceDictionary from)
        {
            if (from.ThemeDictionaries.TryGetValue(theme, out var found) && found is ResourceDictionary themed && themed.TryGetValue(key, out var brush))
                return brush as Brush;
            return from.MergedDictionaries.Reverse().Select(Search).FirstOrDefault(b => b is not null);
        }
    }
}
