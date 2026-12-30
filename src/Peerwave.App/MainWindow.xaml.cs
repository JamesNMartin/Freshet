using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Peerwave.App.Controls;
using Peerwave.App.Views;
using Peerwave.Core;
using Peerwave.Core.Session;
using Peerwave.Network.Vpn;

namespace Peerwave.App;

public sealed partial class MainWindow : Window
{
    readonly TrayIcon tray;
    readonly SemaphoreSlim dialogs = new(1, 1);
    Dictionary<string, Type> pages = new()
    {
        ["torrents"] = typeof(TorrentsPage), ["search"] = typeof(SearchPage), ["feeds"] = typeof(FeedsPage), ["log"] = typeof(LogPage), ["vpn"] = typeof(VpnPage), ["settings"] = typeof(SettingsPage),
    };
    AppBackdrop? backdrop;
    bool really, refreshing;

    public MainWindow()
    {
        App.Window = this; // the first page is created below and needs it
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(Bar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Peerwave.ico"));
        var scale = Interop.Scale(Handle);
        var saved = App.Host.Settings;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        AppWindow.Resize(new(Math.Min(area.Width, (int)((saved.WindowWidth > 0 ? saved.WindowWidth : 1280) * scale)), Math.Min(area.Height, (int)((saved.WindowHeight > 0 ? saved.WindowHeight : 800) * scale))));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            (presenter.PreferredMinimumWidth, presenter.PreferredMinimumHeight) = ((int)(760 * scale), (int)(480 * scale));
        if (saved.WindowMaximized)
            (AppWindow.Presenter as OverlappedPresenter)?.Maximize();

        tray = new TrayIcon(Handle, Path.Combine(AppContext.BaseDirectory, "Assets", "Peerwave.ico")) { Visible = true };
        tray.Opened += ShowFromTray;
        tray.MessageClicked += ShowFromTray;
        tray.Menu = () =>
        [
            ("Open Peerwave", ShowFromTray), ("", null), ("Start all", () => EachTorrent(t => App.Host.Session.Start(t.Id))), ("Stop all", () => EachTorrent(t => App.Host.Session.Stop(t.Id))),
            (App.Host.Settings.AltSpeedEnabled ? "Turn slow mode off" : "Turn slow mode on", () => _ = App.Host.Session.SetAltSpeedAsync(!App.Host.Settings.AltSpeedEnabled)), ("", null),
            ("Exit", () => _ = RequestExitAsync()),
        ];
        AppWindow.Closing += OnClosing;
        AppWindow.Changed += (_, e) =>
        {
            KeepSize();
            if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } && App.Host.Settings.MinimizeToTray && AppWindow.IsVisible)
                AppWindow.Hide();
        };

        var session = App.Host.Session;
        session.Updated += () => Enqueue(() =>
        {
            SpeedHistory.Add(session.Totals.DownloadSpeed, session.Totals.UploadSpeed);
            Refresh();
        });
        session.TorrentAdded += t => Enqueue(() => { if (App.Host.Settings.NotifyOnAdd) tray.Notify("Torrent added", t.Name); });
        session.TorrentFinished += t => Enqueue(() => { if (App.Host.Settings.NotifyOnFinish) tray.Notify("Download finished", t.Name); });
        session.TorrentFailed += t => Enqueue(() => tray.Notify("A torrent has a problem", $"{t.Name}: {t.Error}", warning: true));
        App.Host.Vpn.StatusChanged += _ => Enqueue(ShowVpn);
        Root.ActualThemeChanged += (_, _) =>
        {
            ApplyAppearance();
            ShowVpn();
        };
        ApplyAppearance();
        ShowVpn();
        Nav.SelectedItem = Nav.MenuItems[0];
        // Someone who has not signed in yet cannot download anything, so that comes first.
        if (App.Host.Settings.Network == NetworkMode.VpnOnly && !App.Host.Vpn.IsSignedIn)
            Go("vpn");
        if (App.Host.Settings.LockPasswordHash.Length > 0)
            Lock();
    }

    /// <summary>Written with the rest of the settings when the app closes.</summary>
    void KeepSize()
    {
        var s = App.Host.Settings;
        if (!AppWindow.IsVisible || AppWindow.Presenter is not OverlappedPresenter { State: var state } || state == OverlappedPresenterState.Minimized)
            return;
        s.WindowMaximized = state == OverlappedPresenterState.Maximized;
        if (!s.WindowMaximized)
            (s.WindowWidth, s.WindowHeight) = ((int)(AppWindow.Size.Width / Interop.Scale(Handle)), (int)(AppWindow.Size.Height / Interop.Scale(Handle)));
    }

    public ElementTheme Theme => Root.ActualTheme;
    public nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    void Enqueue(Action action) => DispatcherQueue.TryEnqueue(() => action());

    static void EachTorrent(Action<TorrentSnapshot> run)
    {
        foreach (var torrent in App.Host.Session.Torrents)
            run(torrent);
    }

    // ---- Appearance -------------------------------------------------------------------------------------------

    public void ApplyAppearance()
    {
        var s = App.Host.Settings;
        Root.RequestedTheme = s.Theme switch { AppTheme.Light => ElementTheme.Light, AppTheme.Dark => ElementTheme.Dark, _ => ElementTheme.Default };
        AppWindow.TitleBar.PreferredTheme = s.Theme switch { AppTheme.Light => TitleBarTheme.Light, AppTheme.Dark => TitleBarTheme.Dark, _ => TitleBarTheme.UseDefaultAppMode };
        AppWindow.TitleBar.ButtonForegroundColor = AppWindow.TitleBar.ButtonHoverForegroundColor = Theme == ElementTheme.Light ? Microsoft.UI.Colors.Black : Microsoft.UI.Colors.White;
        if (backdrop == s.Backdrop)
            return;
        backdrop = s.Backdrop;
        SystemBackdrop = s.Backdrop switch
        {
            AppBackdrop.Acrylic => new DesktopAcrylicBackdrop(),
            AppBackdrop.MicaAlt => new MicaBackdrop { Kind = MicaKind.BaseAlt },
            _ => new MicaBackdrop(),
        };
    }

    void Refresh()
    {
        if (refreshing || !AppWindow.IsVisible && !App.Host.Settings.SpeedInTitle)
        {
            UpdateTip();
            return;
        }
        refreshing = true;
        var t = App.Host.Session.Totals;
        DownText.Text = $"↓ {Format.Speed(t.DownloadSpeed, false)}  ({Format.Size(t.SessionDownloaded)})";
        UpText.Text = $"↑ {Format.Speed(t.UploadSpeed, false)}  ({Format.Size(t.SessionUploaded)})";
        DhtText.Text = App.Host.Settings.Dht ? $"DHT: {Format.Count(t.DhtNodes, "node", "nodes")}" : "DHT off";
        DiskText.Text = $"{Format.Size(t.FreeSpace)} free";
        Slow.IsChecked = t.AltSpeed;
        ShowVpn();
        ShowUpdate();
        var title = App.Host.Settings.SpeedInTitle ? $"↓ {Format.Speed(t.DownloadSpeed, false)}  ↑ {Format.Speed(t.UploadSpeed, false)} - Peerwave" : "Peerwave";
        if (Title != title)
            Title = title;
        UpdateTip();
        refreshing = false;
    }

    void UpdateTip()
    {
        var t = App.Host.Session.Totals;
        tray.Tip = $"Peerwave\n↓ {Format.Speed(t.DownloadSpeed, false)}  ↑ {Format.Speed(t.UploadSpeed, false)}\n{App.Host.DescribeNetwork()}";
    }

    void ShowVpn()
    {
        var status = App.Host.Vpn.Status;
        var direct = App.Host.Settings.Network == NetworkMode.Direct;
        (VpnGlyph.Glyph, VpnText.Text, var brush) = direct ? ("\uE785", "No VPN", "CautionBrush") : status.State switch
        {
            VpnState.Connected => ("\uE72E", status.Server?.Label ?? "", "GoodBrush"),
            VpnState.Connecting => ("\uE895", "Connecting", "CautionBrush"),
            VpnState.Reconnecting => ("\uE895", "Reconnecting", "CautionBrush"),
            VpnState.SignedOut => ("\uE785", "Set up VPN", "CautionBrush"),
            _ => ("\uE785", "VPN off", "CautionBrush"),
        };
        VpnGlyph.Foreground = App.Brush(brush);
        StateText.Text = App.Host.DescribeNetwork();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(VpnChip, StateText.Text);
        ToolTipService.SetToolTip(VpnChip, status.Message ?? StateText.Text);
    }

    void ShowUpdate()
    {
        var release = App.Host.Settings.CheckForUpdates ? App.Host.Updates.Available : null;
        UpdateLink.Visibility = release is null ? Visibility.Collapsed : Visibility.Visible;
        if (release is not null)
            UpdateLink.Content = $"Peerwave {release.Version} is available";
    }

    void OnUpdate(object sender, RoutedEventArgs e)
    {
        if (App.Host.Updates.Available is { } release)
            Interop.OpenWeb(release.Page);
    }

    // ---- Navigation -------------------------------------------------------------------------------------------

    public void Go(string tag)
    {
        Nav.SelectedItem = Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>().First(i => (string)i.Tag == tag);
    }

    void OnNavigate(NavigationView sender, NavigationViewSelectionChangedEventArgs e)
    {
        if (e.SelectedItem is NavigationViewItem { Tag: string tag } && Pages.CurrentSourcePageType != pages[tag])
            Pages.Navigate(pages[tag], null, e.RecommendedNavigationTransitionInfo);
        Find.Visibility = e.SelectedItem is NavigationViewItem { Tag: "torrents" } ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnVpnChip(object sender, RoutedEventArgs e) => Go("vpn");
    void OnFindChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs e) => (Pages.Content as TorrentsPage)?.SetSearch(sender.Text);

    void OnFind(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
    {
        Go("torrents");
        Find.Focus(FocusState.Keyboard);
        e.Handled = true;
    }

    void OnSlow(object sender, RoutedEventArgs e) => _ = App.Host.Session.SetAltSpeedAsync(Slow.IsChecked == true);

    // ---- Adding -----------------------------------------------------------------------------------------------

    void OnOpenFile(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs e) => (e.Handled, _) = (true, PickFilesAsync());
    void OnOpenLink(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs e) => (e.Handled, _) = (true, AddLinksAsync());
    void OnCreate(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs e) => (e.Handled, _) = (true, ShowAsync(new CreateDialog()));

    public async Task PickFilesAsync()
    {
        if (await Interop.PickFilesAsync(this, ".torrent") is { Count: > 0 } files)
            await OpenAsync(files);
    }

    public async Task AddLinksAsync()
    {
        var text = "";
        try
        {
            var clip = Clipboard.GetContent();
            if (clip.Contains(StandardDataFormats.Text) && await clip.GetTextAsync() is { } copied && copied.TrimStart().StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
                text = copied.Trim();
        }
        catch (Exception)
        {
            // Another program is holding the clipboard.
        }
        if (await AskAsync("Add from links", "Magnet links, web addresses or info hashes, one per line", text, "Continue", multiline: true) is { } answer)
            await OpenAsync([.. answer.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]);
    }

    /// <summary>Adds everything the user opened, pasted or dropped, with the add dialog when they want one.</summary>
    public async Task OpenAsync(IReadOnlyList<string> sources)
    {
        var problems = new List<string>();
        foreach (var source in sources)
        {
            try
            {
                if (App.Host.Settings.ShowAddDialog)
                {
                    if (await AddDialog.CreateAsync(source) is { } dialog)
                        await ShowAsync(dialog);
                }
                else
                {
                    await App.Host.Session.AddAnyAsync(source, allowLocal: true);
                    if (App.Host.Settings.DeleteTorrentFileAfterAdd && File.Exists(source))
                        File.Delete(source);
                }
            }
            catch (Exception ex)
            {
                problems.Add($"{(source.Length > 80 ? source[..80] + "…" : source)}\n{ex.Message}");
            }
        }
        if (problems.Count > 0)
            await TellAsync(problems.Count == 1 ? "This could not be added" : "Some items could not be added", string.Join("\n\n", problems));
    }

    void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems) || e.DataView.Contains(StandardDataFormats.Text) || e.DataView.Contains(StandardDataFormats.WebLink))
            e.AcceptedOperation = DataPackageOperation.Copy;
    }

    async void OnDrop(object sender, DragEventArgs e)
    {
        List<string> sources = [];
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
            sources = [.. (await e.DataView.GetStorageItemsAsync()).OfType<StorageFile>().Select(f => f.Path).Where(p => p.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))];
        else if (e.DataView.Contains(StandardDataFormats.WebLink))
            sources = [(await e.DataView.GetWebLinkAsync()).ToString()];
        else if (e.DataView.Contains(StandardDataFormats.Text))
            sources = [.. (await e.DataView.GetTextAsync()).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        // Dropped text can come from a web page, so it may not name a file on this computer.
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            sources.RemoveAll(s => !s.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) && !s.StartsWith("http", StringComparison.OrdinalIgnoreCase) && s.Length is not (32 or 40));
        await OpenAsync(sources);
    }

    // ---- Dialogs ----------------------------------------------------------------------------------------------

    /// <summary>WinUI allows one dialog at a time; the rest wait their turn.</summary>
    public async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        await dialogs.WaitAsync();
        try
        {
            dialog.XamlRoot = Root.XamlRoot;
            dialog.RequestedTheme = Root.RequestedTheme;
            return await dialog.ShowAsync();
        }
        finally
        {
            dialogs.Release();
        }
    }

    public Task TellAsync(string title, string text)
        => ShowAsync(new ContentDialog { Title = title, Content = new ScrollViewer { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } }, CloseButtonText = "Close" });

    public async Task<bool> ConfirmAsync(string title, string text, string action)
        => await ShowAsync(new ContentDialog
        {
            Title = title, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, PrimaryButtonText = action, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        }) == ContentDialogResult.Primary;

    public async Task<string?> AskAsync(string title, string label, string value, string action, bool multiline = false)
    {
        var box = new TextBox { Header = label, Text = value, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap, MinWidth = 440, MaxHeight = 260, Height = multiline ? 180 : double.NaN };
        box.SelectAll();
        var dialog = new ContentDialog { Title = title, Content = box, PrimaryButtonText = action, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };
        return await ShowAsync(dialog) == ContentDialogResult.Primary && box.Text.Trim().Length > 0 ? box.Text.Trim() : null;
    }

    /// <summary>Runs an action and shows what went wrong, if anything did.</summary>
    public async Task TryAsync(Func<Task> action, string failure = "That did not work")
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            await TellAsync(failure, ex.Message);
        }
    }

    // ---- Window and lock --------------------------------------------------------------------------------------

    public void ShowFromTray()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
        Interop.BringToFront(Handle);
    }

    void OnClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (really)
            return;
        e.Cancel = true;
        if (App.Host.Settings.CloseToTray)
            sender.Hide();
        else
            _ = RequestExitAsync();
    }

    public async Task RequestExitAsync()
    {
        var active = App.Host.Session.Torrents.Count(t => t.IsRunning);
        if (App.Host.Settings.ConfirmExit && active > 0)
        {
            ShowFromTray();
            if (!await ConfirmAsync("Exit Peerwave?", $"{Format.Count(active, "torrent is", "torrents are")} still running and will stop until you open the app again.", "Exit"))
                return;
        }
        await App.Current.ExitAsync();
    }

    public void PrepareToClose()
    {
        really = true;
        tray.Dispose();
        AppWindow.Hide();
    }

    void OnLock(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs e) => (e.Handled, _) = (true, LockAsync());

    public async Task LockAsync()
    {
        if (App.Host.Settings.LockPasswordHash.Length == 0)
        {
            if (await AskPasswordAsync("Set a lock password", "It is asked for each time the app is locked or opened. You can remove it in Settings.") is not { } password)
                return;
            var next = App.Host.Settings.Clone();
            next.LockPasswordHash = Passwords.Hash(password);
            await App.Host.ApplySettingsAsync(next);
        }
        Lock();
    }

    public async Task<string?> AskPasswordAsync(string title, string text)
    {
        var box = new PasswordBox { Header = "Password", MinWidth = 320 };
        var panel = new StackPanel { Spacing = 12, Children = { new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, box } };
        return await ShowAsync(new ContentDialog { Title = title, Content = panel, PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary }) == ContentDialogResult.Primary && box.Password.Length > 0 ? box.Password : null;
    }

    void Lock()
    {
        LockScreen.Visibility = Visibility.Visible;
        Nav.IsEnabled = Bar.IsEnabled = Slow.IsEnabled = UpdateLink.IsEnabled = false;
        LockPassword.Focus(FocusState.Programmatic);
    }

    async void OnUnlock(object sender, RoutedEventArgs e)
    {
        var (password, hash) = (LockPassword.Password, App.Host.Settings.LockPasswordHash);
        var right = await Task.Run(() => Passwords.Verify(password, hash));
        LockPassword.Password = "";
        LockError.Visibility = right ? Visibility.Collapsed : Visibility.Visible;
        if (!right)
            return;
        LockScreen.Visibility = Visibility.Collapsed;
        Nav.IsEnabled = Bar.IsEnabled = Slow.IsEnabled = UpdateLink.IsEnabled = true;
    }

    void OnLockKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
            OnUnlock(sender, e);
    }
}
