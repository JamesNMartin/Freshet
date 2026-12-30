using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Peerwave.Core;
using Peerwave.Core.Services;
using Peerwave.Core.Web;

namespace Peerwave.App.Views;

/// <summary>Every change is saved at once, a moment after typing stops.</summary>
public sealed partial class SettingsPage : Page
{
    readonly Dictionary<string, Action> sections;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    readonly List<Action<AppSettings>> pending = [];
    static AppSettings S => App.Host.Settings;

    public SettingsPage()
    {
        InitializeComponent();
        sections = new()
        {
            ["Appearance"] = Appearance, ["Downloads"] = Downloads, ["Connection"] = Connection, ["Speed"] = Speed, ["BitTorrent"] = BitTorrent, ["Feeds and search"] = Feeds, ["Remote access"] = Web, ["Automation"] = Automate, ["About"] = About,
        };
        Sections.ItemsSource = sections.Keys.ToList();
        timer.Tick += (_, _) => _ = SaveAsync();
        Unloaded += (_, _) =>
        {
            App.Host.WebChanged -= OnWebChanged;
            _ = SaveAsync();
        };
        Sections.SelectedIndex = 0;
        Loaded += (_, _) =>
        {
            App.Host.WebChanged += OnWebChanged;
            OnSection(this, null);
        };
    }

    void OnSection(object sender, SelectionChangedEventArgs? e)
    {
        Body.Children.Clear();
        if (Sections.SelectedItem is string name)
            sections[name]();
        Scroller.ChangeView(null, 0, null, true);
    }

    void Change(Action<AppSettings> change)
    {
        pending.Add(change);
        timer.Stop();
        timer.Start();
    }

    async Task SaveAsync()
    {
        timer.Stop();
        if (pending.Count == 0)
            return;
        var next = S.Clone();
        pending.ForEach(change => change(next));
        pending.Clear();
        await App.Window.TryAsync(() => Task.Run(() => App.Host.ApplySettingsAsync(next)), "The settings could not be applied");
        App.Window.ApplyAppearance();
    }

    // ---- Rows -------------------------------------------------------------------------------------------------

    void Head(string text) => Body.Children.Add(new TextBlock { Text = text, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], Margin = new(0, Body.Children.Count == 0 ? 0 : 20, 0, 4) });

    void Row(string title, string? detail, FrameworkElement control)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap } } };
        if (detail is not null)
            text.Children.Add(Ui.Dim(detail));
        control.VerticalAlignment = VerticalAlignment.Center;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(control, title);
        Grid.SetColumn(control, 1);
        Body.Children.Add(new Grid
        {
            ColumnSpacing = 24, MinHeight = 60, Padding = new(16, 10, 16, 10), Style = (Style)Application.Current.Resources["SettingsRow"],
            ColumnDefinitions = { new(), new() { Width = GridLength.Auto } }, Children = { text, control },
        });
    }

    void Switch(string title, string? detail, Func<AppSettings, bool> get, Action<AppSettings, bool> set)
    {
        var toggle = new ToggleSwitch { IsOn = get(S), OnContent = "On", OffContent = "Off", MinWidth = 0 };
        toggle.Toggled += (_, _) => Change(s => set(s, toggle.IsOn));
        Row(title, detail, toggle);
    }

    void Number(string title, string? detail, Func<AppSettings, double> get, Action<AppSettings, double> set, double minimum = 0, double maximum = 1_000_000)
    {
        var box = new NumberBox { Value = get(S), Minimum = minimum, Maximum = maximum, Width = 150, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        box.ValueChanged += (_, e) =>
        {
            if (double.IsNaN(e.NewValue))
                box.Value = get(S);
            else
                Change(s => set(s, e.NewValue));
        };
        Row(title, detail, box);
    }

    void Text(string title, string? detail, Func<AppSettings, string> get, Action<AppSettings, string> set, string hint = "", double width = 300)
    {
        var box = new TextBox { Text = get(S), PlaceholderText = hint, Width = width };
        box.TextChanged += (_, _) => Change(s => set(s, box.Text.Trim()));
        Row(title, detail, box);
    }

    void Secret(string title, string? detail, Func<AppSettings, string> get, Action<AppSettings, string> set)
    {
        var box = new PasswordBox { Password = get(S), Width = 300 };
        box.PasswordChanged += (_, _) => Change(s => set(s, box.Password));
        Row(title, detail, box);
    }

    void Lines(string title, string? detail, Func<AppSettings, List<string>> get, Action<AppSettings, List<string>> set)
    {
        var box = new TextBox { Text = string.Join("\r", get(S)), AcceptsReturn = true, Width = 380, Height = 110, TextWrapping = TextWrapping.NoWrap };
        box.TextChanged += (_, _) => Change(s => set(s, [.. box.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]));
        Row(title, detail, box);
    }

    void Pick<T>(string title, string? detail, Func<AppSettings, T> get, Action<AppSettings, T> set, params (string, T)[] options)
    {
        var box = Ui.Choice("", get(S), options);
        (box.Header, box.MinWidth) = (null, 200);
        box.SelectionChanged += (_, _) => Change(s => set(s, box.Value<T>()));
        Row(title, detail, box);
    }

    void PathRow(string title, string? detail, Func<AppSettings, string> get, Action<AppSettings, string> set, bool folder, params string[] types)
    {
        var box = new TextBox { Text = get(S), Width = 300 };
        box.TextChanged += (_, _) => Change(s => set(s, box.Text.Trim()));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, title);
        Row(title, detail, Ui.WithButton(box, "Browse", async () => box.Text = (folder ? await Interop.PickFolderAsync(App.Window) : await Interop.PickFileAsync(App.Window, types)) ?? box.Text));
    }

    void Act(string title, string? detail, string button, Func<Task> run)
    {
        var control = new Button { Content = button };
        control.Click += async (_, _) => { await SaveAsync(); await App.Window.TryAsync(run); };
        Row(title, detail, control);
    }

    void Again() => DispatcherQueue.TryEnqueue(() => OnSection(this, null));

    async Task NowAsync(Action<AppSettings> change)
    {
        pending.Add(change);
        await SaveAsync();
        Again();
    }

    // ---- Sections ---------------------------------------------------------------------------------------------

    void Appearance()
    {
        Pick("Theme", null, s => s.Theme, (s, v) => s.Theme = v, ("Same as Windows", AppTheme.System), ("Light", AppTheme.Light), ("Dark", AppTheme.Dark));
        Pick("Window background", "Mica picks up your wallpaper. Acrylic shows what is behind the window.", s => s.Backdrop, (s, v) => s.Backdrop = v, ("Mica", AppBackdrop.Mica), ("Mica, stronger tint", AppBackdrop.MicaAlt), ("Acrylic", AppBackdrop.Acrylic));
        Pick("Accent colour", "Changes the next time Peerwave starts.", s => s.Accent, (s, v) => s.Accent = v, ("Same as Windows", ""), ("Blue", "#0078D4"), ("Teal", "#038387"), ("Green", "#107C10"), ("Purple", "#744DA9"), ("Pink", "#C239B3"), ("Red", "#D13438"), ("Orange", "#CA5010"));
        Switch("Show speeds in the window title", null, s => s.SpeedInTitle, (s, v) => s.SpeedInTitle = v);
        Head("Window");
        Switch("Keep running when the window is closed", "The app stays in the notification area.", s => s.CloseToTray, (s, v) => s.CloseToTray = v);
        Switch("Hide when minimised", null, s => s.MinimizeToTray, (s, v) => s.MinimizeToTray = v);
        Switch("Start with Windows", null, s => s.StartWithWindows, (s, v) => s.StartWithWindows = v);
        Switch("Start hidden", null, s => s.StartMinimized, (s, v) => s.StartMinimized = v);
        Switch("Ask before exiting while torrents run", null, s => s.ConfirmExit, (s, v) => s.ConfirmExit = v);
        Switch("Ask before removing torrents", "Without this, removing keeps the downloaded files.", s => s.ConfirmRemove, (s, v) => s.ConfirmRemove = v);
        (string, DoubleClickAction)[] actions = [("Start or stop", DoubleClickAction.StartOrStop), ("Show in folder", DoubleClickAction.OpenFolder), ("Show limits", DoubleClickAction.ShowOptions), ("Do nothing", DoubleClickAction.Nothing)];
        Pick("Double-click an unfinished torrent", null, s => s.DoubleClick, (s, v) => s.DoubleClick = v, actions);
        Pick("Double-click a finished torrent", null, s => s.DoubleClickCompleted, (s, v) => s.DoubleClickCompleted = v, actions);
        Head("Notifications and power");
        Switch("Tell me when a torrent is added", null, s => s.NotifyOnAdd, (s, v) => s.NotifyOnAdd = v);
        Switch("Tell me when a download finishes", null, s => s.NotifyOnFinish, (s, v) => s.NotifyOnFinish = v);
        Switch("Keep the computer awake while downloading", null, s => s.PreventSleepDownloading, (s, v) => s.PreventSleepDownloading = v);
        Switch("Keep the computer awake while seeding", null, s => s.PreventSleepSeeding, (s, v) => s.PreventSleepSeeding = v);
        Head("Windows");
        Act("Torrent files and magnet links", "Offers Peerwave to Windows, then opens the page where you choose it.", "Set up", () => { WindowsIntegration.RegisterHandlers(); return Task.CompletedTask; });
        if (S.LockPasswordHash.Length > 0)
            Act("Lock password", "Asked for when the app opens and after Ctrl+L.", "Remove", () => NowAsync(s => s.LockPasswordHash = ""));
        else
            Act("Lock password", "Hides the window until the password is entered. Lock with Ctrl+L.", "Set", async () =>
            {
                if (await App.Window.AskPasswordAsync("Set a lock password", "It keeps others from using this window. It does not encrypt your files.") is { } password)
                    await NowAsync(s => s.LockPasswordHash = Passwords.Hash(password));
            });
    }

    void Downloads()
    {
        PathRow("Save downloads in", null, s => s.SavePath, (s, v) => { if (Path.IsPathFullyQualified(v)) s.SavePath = v; }, folder: true);
        Switch("Keep unfinished downloads somewhere else", null, s => s.UseIncompletePath, (s, v) => s.UseIncompletePath = v);
        PathRow("Folder for unfinished downloads", null, s => s.IncompletePath, (s, v) => s.IncompletePath = v, folder: true);
        Switch("Move torrents when their category changes", "Also moves them when the save folder above changes.", s => s.AutomaticManagement, (s, v) => s.AutomaticManagement = v);
        Head("Adding torrents");
        Switch("Show the add window", null, s => s.ShowAddDialog, (s, v) => s.ShowAddDialog = v);
        Switch("Add without starting", null, s => s.AddStopped, (s, v) => s.AddStopped = v);
        Switch("Add to the top of the queue", null, s => s.AddToTopOfQueue, (s, v) => s.AddToTopOfQueue = v);
        Pick("Folder for each torrent", null, s => s.Layout, (s, v) => s.Layout = v, ("As in the torrent", ContentLayout.Original), ("Always make a folder", ContentLayout.Subfolder), ("No folder", ContentLayout.NoSubfolder));
        Pick("Stop after", null, s => s.AddStopCondition, (s, v) => s.AddStopCondition = v, ("Do not stop", StopCondition.None), ("Details are received", StopCondition.MetadataReceived), ("Files are checked", StopCondition.FilesChecked));
        Switch("Add new trackers from duplicates", "When a torrent is already in the list.", s => s.MergeTrackersOnDuplicate, (s, v) => s.MergeTrackersOnDuplicate = v);
        Switch("Delete torrent files after adding them", null, s => s.DeleteTorrentFileAfterAdd, (s, v) => s.DeleteTorrentFileAfterAdd = v);
        PathRow("Keep a copy of every torrent file in", null, s => s.BackupTorrentFolder, (s, v) => s.BackupTorrentFolder = v, folder: true);
        Lines("Never download these files", "One pattern per line, such as *.exe", s => s.ExcludedFileNames, (s, v) => s.ExcludedFileNames = v);
        Switch("Add torrents found inside torrents", "When a finished download contains .torrent files.", s => s.AddNestedTorrents, (s, v) => s.AddNestedTorrents = v);
        Lines("Cookies for downloading torrent files", "One per line: a site, a space, then name=value. Stored encrypted.", s => [.. s.Cookies.Split('\n', StringSplitOptions.RemoveEmptyEntries)], (s, v) => s.Cookies = string.Join('\n', v));
        Head("Files on disk");
        Switch("Mark unfinished files", "Adds .!mt to the name until a file is complete.", s => s.PartialSuffix, (s, v) => s.PartialSuffix = v);
        Switch("Reserve space at the start", null, s => s.Preallocate, (s, v) => s.Preallocate = v);
        Switch("Use the Recycle Bin", "For files deleted together with a torrent. Drives without a Recycle Bin delete them for good.", s => s.UseRecycleBin, (s, v) => s.UseRecycleBin = v);
        Switch("Mark files as coming from the internet", "Lets Windows check programs before they first run.", s => s.MarkDownloads, (s, v) => s.MarkDownloads = v);
        Switch("Check downloads again when they finish", null, s => s.RecheckOnFinish, (s, v) => s.RecheckOnFinish = v);
    }

    void Connection()
    {
        Act("VPN", App.Host.DescribeNetwork(), "Open VPN", () => { App.Window.Go("vpn"); return Task.CompletedTask; });
        Text("Network address to use without the VPN", "Leave empty for any. Torrents are blocked if this computer does not have the address.", s => s.BindAddress, (s, v) => s.BindAddress = v);
        Head("Peers");
        Pick("Protocol", null, s => s.Transport, (s, v) => s.Transport = v, ("TCP and uTP", TransportMode.TcpAndUtp), ("TCP", TransportMode.TcpOnly), ("uTP", TransportMode.UtpOnly));
        Number("Port for incoming connections", "In the VPN tunnel this only matters if your provider forwards a port to you. Then enter that port here.", s => s.ListenPort, (s, v) => s.ListenPort = (int)v, 1, 65535);
        Switch("Open the port on my router", "Uses UPnP or NAT-PMP. Never used with the VPN.", s => s.PortForwarding, (s, v) => s.PortForwarding = v);
        Number("Most connections", null, s => s.MaxConnections, (s, v) => s.MaxConnections = (int)v, 1, 10000);
        Number("Most connections for one torrent", null, s => s.MaxConnectionsPerTorrent, (s, v) => s.MaxConnectionsPerTorrent = (int)v, 1, 10000);
        Number("Upload slots for one torrent", null, s => s.MaxUploadSlotsPerTorrent, (s, v) => s.MaxUploadSlotsPerTorrent = (int)v, 1, 1000);
        Head("Proxy");
        Pick("Proxy", "Used inside the VPN tunnel when that is on. Carries TCP only, so DHT and UDP trackers stop.", s => s.Proxy, (s, v) => s.Proxy = v, ("None", ProxyKind.None), ("SOCKS5", ProxyKind.Socks5), ("HTTP", ProxyKind.Http));
        Text("Server", null, s => s.ProxyHost, (s, v) => s.ProxyHost = v);
        Number("Port", null, s => s.ProxyPort, (s, v) => s.ProxyPort = (int)v, 1, 65535);
        Text("User name", null, s => s.ProxyUser, (s, v) => s.ProxyUser = v);
        Secret("Password", null, s => s.ProxyPassword, (s, v) => s.ProxyPassword = v);
        Head("Blocked addresses");
        Switch("Use a block list", null, s => s.IpFilterEnabled, (s, v) => s.IpFilterEnabled = v);
        PathRow("Block list file", "A .dat, .p2p or .p2b file.", s => s.IpFilterPath, (s, v) => s.IpFilterPath = v, folder: false, ".dat", ".p2p", ".p2b", ".txt");
        Lines("Banned peers", "One address per line.", s => s.BannedPeers, (s, v) => s.BannedPeers = v);
        Switch("Refuse peers on ports below 1024", null, s => s.BlockPrivilegedPorts, (s, v) => s.BlockPrivilegedPorts = v);
        Head("Dynamic DNS");
        Pick("Provider", "Points a host name at the address other peers see. With the VPN on, that is the VPN server.", s => s.DynamicDns, (s, v) => s.DynamicDns = v, ("None", DynamicDnsProvider.None), ("DynDNS", DynamicDnsProvider.DynDns), ("No-IP", DynamicDnsProvider.NoIp));
        Text("Host name", null, s => s.DynamicDnsHost, (s, v) => s.DynamicDnsHost = v);
        Text("User name for dynamic DNS", null, s => s.DynamicDnsUser, (s, v) => s.DynamicDnsUser = v);
        Secret("Password for dynamic DNS", null, s => s.DynamicDnsPassword, (s, v) => s.DynamicDnsPassword = v);
    }

    void Speed()
    {
        Head("Normal limits, in KiB/s (0 for none)");
        Number("Download", null, s => s.DownloadLimit, (s, v) => s.DownloadLimit = (int)v);
        Number("Upload", null, s => s.UploadLimit, (s, v) => s.UploadLimit = (int)v);
        Head("Slow mode limits, in KiB/s");
        Number("Download in slow mode", null, s => s.AltDownloadLimit, (s, v) => s.AltDownloadLimit = (int)v);
        Number("Upload in slow mode", null, s => s.AltUploadLimit, (s, v) => s.AltUploadLimit = (int)v);
        Head("Schedule");
        Switch("Turn slow mode on by the clock", null, s => s.ScheduleEnabled, (s, v) => s.ScheduleEnabled = v);
        TimePicker Clock(Func<AppSettings, TimeOnly> get, Action<AppSettings, TimeOnly> set)
        {
            var picker = new TimePicker { Time = get(S).ToTimeSpan() };
            picker.TimeChanged += (_, e) => Change(s => set(s, TimeOnly.FromTimeSpan(e.NewTime)));
            return picker;
        }
        Row("From", null, Clock(s => s.ScheduleFrom, (s, v) => s.ScheduleFrom = v));
        Row("Until", null, Clock(s => s.ScheduleTo, (s, v) => s.ScheduleTo = v));
        Pick("Days", null, s => s.ScheduleDays, (s, v) => s.ScheduleDays = v, ("Every day", ScheduleDays.Every), ("Monday to Friday", ScheduleDays.Weekdays), ("Weekends", ScheduleDays.Weekends));
    }

    void BitTorrent()
    {
        Head("Finding peers");
        Switch("DHT", "Finds peers without a tracker.", s => s.Dht, (s, v) => s.Dht = v);
        Switch("Peer exchange", "Peers tell each other about more peers.", s => s.PeerExchange, (s, v) => s.PeerExchange = v);
        Switch("Local peer discovery", "Finds peers on your own network. Never used with the VPN.", s => s.LocalDiscovery, (s, v) => s.LocalDiscovery = v);
        Pick("Encryption between peers", "Hides the protocol from simple filters. It does not hide your address.", s => s.Encryption, (s, v) => s.Encryption = v, ("Prefer", EncryptionMode.Prefer), ("Require", EncryptionMode.Require), ("Off", EncryptionMode.Disable));
        Lines("Add these trackers to new torrents", "One per line. Private torrents are left alone.", s => s.ExtraTrackers, (s, v) => s.ExtraTrackers = v);
        Text("Also add trackers from this list", "The address of a text file with one tracker per line, read once a day.", s => s.ExtraTrackersUrl, (s, v) => s.ExtraTrackersUrl = v, "https://");
        Head("Queue");
        Switch("Limit how many torrents run at once", null, s => s.QueueingEnabled, (s, v) => s.QueueingEnabled = v);
        Number("Downloads", "0 for no limit", s => s.MaxActiveDownloads, (s, v) => s.MaxActiveDownloads = (int)v);
        Number("Seeding", "0 for no limit", s => s.MaxActiveSeeds, (s, v) => s.MaxActiveSeeds = (int)v);
        Number("In total", "0 for no limit", s => s.MaxActiveTorrents, (s, v) => s.MaxActiveTorrents = (int)v);
        Switch("Do not count slow torrents", null, s => s.IgnoreSlowTorrents, (s, v) => s.IgnoreSlowTorrents = v);
        Number("Slow means downloading below, in KiB/s", null, s => s.SlowDownloadRate, (s, v) => s.SlowDownloadRate = (int)v);
        Number("Or uploading below, in KiB/s", null, s => s.SlowUploadRate, (s, v) => s.SlowUploadRate = (int)v);
        Number("For this many seconds", null, s => s.SlowSeconds, (s, v) => s.SlowSeconds = (int)v, 1);
        Head("Stop seeding (-1 for never)");
        Number("At this ratio", null, s => s.RatioLimit, (s, v) => s.RatioLimit = v, -1);
        Number("After seeding for this many minutes", null, s => s.SeedingMinutesLimit, (s, v) => s.SeedingMinutesLimit = (int)v, -1);
        Number("After this many idle minutes", null, s => s.InactiveSeedingMinutesLimit, (s, v) => s.InactiveSeedingMinutesLimit = (int)v, -1);
        Pick("Then", null, s => s.ShareAction, (s, v) => s.ShareAction = v, ("Stop the torrent", ShareLimitAction.Stop), ("Remove it", ShareLimitAction.Remove), ("Remove it and its files", ShareLimitAction.RemoveWithContent), ("Switch to super seeding", ShareLimitAction.SuperSeed));
        Head("Advanced");
        Switch("Show the country of each peer", "Downloads a country list once a month, over the same connection as your torrents.", s => s.ShowCountries, (s, v) => s.ShowCountries = v);
        Switch("Show the host name of each peer", "Asks for the names over the same connection as your torrents.", s => s.ShowHostNames, (s, v) => s.ShowHostNames = v);
        Lines("DHT starting points", "One host:port per line. Leave empty for the usual ones.", s => s.DhtNodes, (s, v) => s.DhtNodes = v);
        Switch("Run a tracker", App.Host.TrackerError is { } problem ? $"Not running: {problem}" : "For sharing with people who can reach this computer. Most VPNs let nobody in, so it is of little use with one.", s => s.TrackerEnabled, (s, v) => s.TrackerEnabled = v);
        Number("Tracker port", null, s => s.TrackerPort, (s, v) => s.TrackerPort = (int)v, 1, 65535);
        Number("Memory for disk writes, in MiB", null, s => s.DiskCacheMiB, (s, v) => s.DiskCacheMiB = (int)v, 0, 1024);
        Switch("Also keep recently read data in that memory", "Helps when many peers want the same parts.", s => s.CacheReads, (s, v) => s.CacheReads = v);
        Number("Fastest disk reading, in MiB/s", "0 for no limit", s => s.DiskReadLimit, (s, v) => s.DiskReadLimit = (int)v, 0, 2000);
        Number("Fastest disk writing, in MiB/s", "0 for no limit", s => s.DiskWriteLimit, (s, v) => s.DiskWriteLimit = (int)v, 0, 2000);
        Number("Give up on a silent peer after, in seconds", null, s => s.RequestTimeoutSeconds, (s, v) => s.RequestTimeoutSeconds = (int)v, 5, 600);
        Number("Save progress every, in seconds", null, s => s.SaveSeconds, (s, v) => s.SaveSeconds = (int)v, 5, 3600);
        Number("Port to tell others", "Only if your router uses another port than this computer. 0 for the same.", s => s.ReportedPort, (s, v) => s.ReportedPort = (int)v, 0, 65535);
        Number("Most open files", null, s => s.MaxOpenFiles, (s, v) => s.MaxOpenFiles = (int)v, 8, 10000);
        Number("Most connection attempts at once", null, s => s.MaxHalfOpen, (s, v) => s.MaxHalfOpen = (int)v, 1, 1000);
    }

    void Feeds()
    {
        Head("Feeds");
        Switch("Check feeds regularly", null, s => s.RssEnabled, (s, v) => s.RssEnabled = v);
        Number("Minutes between checks", null, s => s.RssRefreshMinutes, (s, v) => s.RssRefreshMinutes = (int)v, 1);
        Number("Articles to keep for each feed", null, s => s.RssMaxArticles, (s, v) => s.RssMaxArticles = (int)v, 1, 10000);
        Switch("Download with rules", null, s => s.RssAutoDownload, (s, v) => s.RssAutoDownload = v);
        Switch("Let rules take repacks and proper releases", null, s => s.RssDownloadRepacks, (s, v) => s.RssDownloadRepacks = v);
        Head("Search");
        PathRow("Python", App.Host.Search.FindPython() is { } found ? $"Found: {found}" : "Not found. Only search plugins need it.", s => s.PythonPath, (s, v) => s.PythonPath = v, folder: false, ".exe");
    }

    readonly InfoBar webStatus = new() { IsClosable = false };

    void OnWebChanged() => DispatcherQueue.TryEnqueue(ShowWebStatus);

    void ShowWebStatus()
    {
        var (address, error) = (App.Host.WebAddress, App.Host.WebError);
        webStatus.IsOpen = address is not null || error is not null;
        var exposed = error is null && WebServer.IsExposed(S);
        webStatus.Severity = error is not null ? InfoBarSeverity.Error : exposed ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
        webStatus.Title = error is null ? "The web interface is running" : "The web interface is not running";
        webStatus.Message = error ?? (exposed ? $"{address}. Without a certificate, the password crosses your network unencrypted." : address ?? "");
        webStatus.ActionButton = error is null && address is not null ? new HyperlinkButton { Content = "Open", NavigateUri = new(address) } : null;
    }

    static async Task<string?> AskWebPasswordAsync()
    {
        if (await App.Window.AskPasswordAsync("Web interface password", "Use at least 8 characters.") is not { } password)
            return null;
        return password.Length < 8 ? throw new ArgumentException("The password is too short.") : Passwords.Hash(password);
    }

    void Web()
    {
        Body.Children.Add(webStatus);
        ShowWebStatus();
        var toggle = new ToggleSwitch { IsOn = S.WebEnabled, OnContent = "On", OffContent = "Off", MinWidth = 0 };
        toggle.Toggled += async (_, _) =>
        {
            if (!toggle.IsOn || S.WebPasswordHash.Length > 0)
            {
                Change(s => s.WebEnabled = toggle.IsOn);
                return;
            }
            // It never runs without a password, so ask now instead of failing quietly.
            await App.Window.TryAsync(async () =>
            {
                if (await AskWebPasswordAsync() is { } hash)
                    await NowAsync(s => (s.WebPasswordHash, s.WebEnabled) = (hash, true));
            });
            if (S.WebPasswordHash.Length == 0)
                toggle.IsOn = false;
        };
        Row("Control Peerwave from a browser", "Needs a password. Also works with apps that support the qBittorrent Web API.", toggle);
        Text("User name", null, s => s.WebUser, (s, v) => s.WebUser = v);
        Act("Password", S.WebPasswordHash.Length > 0 ? "A password is set." : "No password yet.", S.WebPasswordHash.Length > 0 ? "Change" : "Set", async () =>
        {
            if (await AskWebPasswordAsync() is { } hash)
                await NowAsync(s => s.WebPasswordHash = hash);
        });
        Act("API key", S.WebApiKeyHash.Length > 0 ? "A key is set. A new one replaces it." : "For apps that sign in with a key.", "Create", async () =>
        {
            var (key, hash) = WebServer.CreateApiKey();
            await NowAsync(s => s.WebApiKeyHash = hash);
            await App.Window.TellAsync("Copy this key now", key + "\n\nIt is not shown again.");
        });
        Head("Network");
        Text("Listen on", "127.0.0.1 allows only this computer. Use 0.0.0.0 to reach it from your home network.", s => s.WebAddress, (s, v) => { if (v is "*" || System.Net.IPAddress.TryParse(v, out _)) s.WebAddress = v; });
        Number("Port", null, s => s.WebPort, (s, v) => s.WebPort = (int)v, 1, 65535);
        Act("Encrypt the connection", "Makes a certificate for this computer. Browsers warn about it on the first visit, and other apps may have to be told to accept it.", "Create certificate", async () =>
        {
            var path = Path.Combine(App.Host.DataDirectory, "web-certificate.pfx");
            var (password, fingerprint) = WebServer.CreateCertificate(path);
            await NowAsync(s => (s.WebCertificatePath, s.WebCertificatePassword) = (path, password));
            await App.Window.TellAsync("The certificate was created", $"The web interface now needs an address that starts with https.\n\nWhen a browser warns you, compare the certificate's SHA-256 fingerprint before you continue:\n\n{fingerprint}");
        });
        PathRow("HTTPS certificate", "A .pfx file. Without one, the password crosses your network unencrypted.", s => s.WebCertificatePath, (s, v) => s.WebCertificatePath = v, folder: false, ".pfx", ".p12");
        Secret("Certificate password", null, s => s.WebCertificatePassword, (s, v) => s.WebCertificatePassword = v);
        Lines("Extra host names", "Only needed behind a reverse proxy or with your own domain.", s => s.WebHostNames, (s, v) => s.WebHostNames = v);
        Head("Protection");
        Lines("Folders it may save in", "One per line. The folders you chose for downloads, categories, feeds and watched folders are always allowed. Every other folder is refused.", s => s.WebSaveFolders, (s, v) => s.WebSaveFolders = [.. v.Where(Path.IsPathFullyQualified)]);
        Switch("No password from this computer", null, s => s.WebBypassLocalhost, (s, v) => s.WebBypassLocalhost = v);
        Lines("Networks that need no password", "Such as 192.168.1.0/24, one per line. Everyone there gets full control.", s => s.WebTrustedNetworks, (s, v) => s.WebTrustedNetworks = v);
        Lines("Trusted reverse proxies", "Addresses whose X-Forwarded-For header is believed, one per line.", s => s.WebTrustedProxies, (s, v) => s.WebTrustedProxies = v);
        Lines("Extra response headers", "Name: value, one per line.", s => s.WebHeaders, (s, v) => s.WebHeaders = v);
        PathRow("Use another web interface", "A folder that contains \"public\". Only use one you trust.", s => s.WebFolder, (s, v) => s.WebFolder = v, folder: true);
        Number("Wrong passwords before a lockout", null, s => s.WebMaxFailures, (s, v) => s.WebMaxFailures = (int)v, 1, 100);
        Number("Lockout in seconds", null, s => s.WebBanSeconds, (s, v) => s.WebBanSeconds = (int)v, 1);
        Number("Sign out after idle seconds", null, s => s.WebSessionSeconds, (s, v) => s.WebSessionSeconds = (int)v, 60, 31_536_000);
    }

    void Automate()
    {
        Head("Run a program");
        var help = string.Join("   ", Automation.Placeholders.Select(p => $"{p.Key} {p.Value}"));
        Text("When a torrent is added", null, s => s.RunOnAdded, (s, v) => s.RunOnAdded = v, "\"C:\\Tools\\script.exe\" \"%N\"", 380);
        Text("When a download finishes", null, s => s.RunOnFinished, (s, v) => s.RunOnFinished = v, "\"C:\\Tools\\script.exe\" \"%F\"", 380);
        Body.Children.Add(Ui.Dim(help));
        Body.Children.Add(Ui.Dim("Where a value could be read as a command, as in cmd or powershell -Command, its special characters become _. Scripts find the unchanged values in variables such as PEERWAVE_NAME and PEERWAVE_PATH."));
        Head("Watched folders");
        foreach (var folder in S.WatchFolders)
            Act(folder.Path, folder.Category.Length > 0 ? $"Category: {folder.Category}" : "Torrent files put here are added and then deleted.", "Remove", () => NowAsync(s => s.WatchFolders.RemoveAll(f => f.Path == folder.Path)));
        Act("Watch another folder", "Torrent files and .magnet files put there are added, then deleted.", "Add", async () =>
        {
            if (await Interop.PickFolderAsync(App.Window) is not { } path)
                return;
            var category = Ui.Choice("Category", "", [("None", ""), .. App.Host.Session.Categories.Keys.Order().Select(c => (c, c))]);
            await App.Window.ShowAsync(new ContentDialog { Title = "Watch this folder", PrimaryButtonText = "Add", Content = new StackPanel { Spacing = 12, Width = 380, Children = { new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap }, category } } });
            await NowAsync(s => { s.WatchFolders.RemoveAll(f => f.Path == path); s.WatchFolders.Add(new WatchFolder { Path = path, Category = category.Value<string>() }); });
        });
        Head("Mail when a download finishes");
        Switch("Send mail", "Goes through the same connection as your torrents.", s => s.MailEnabled, (s, v) => s.MailEnabled = v);
        Text("Server", null, s => s.MailServer, (s, v) => s.MailServer = v);
        Number("Port", null, s => s.MailPort, (s, v) => s.MailPort = (int)v, 1, 65535);
        Switch("Secure connection", "Needed to sign in.", s => s.MailTls, (s, v) => s.MailTls = v);
        Text("From", null, s => s.MailFrom, (s, v) => s.MailFrom = v);
        Text("To", null, s => s.MailTo, (s, v) => s.MailTo = v);
        Text("User name", null, s => s.MailUser, (s, v) => s.MailUser = v);
        Secret("Password", null, s => s.MailPassword, (s, v) => s.MailPassword = v);
        Act("Check these settings", null, "Send a test", async () =>
        {
            await App.Host.Automation.SendTestMailAsync();
            await App.Window.TellAsync("Sent", "The mail server accepted the test message.");
        });
    }

    void About()
    {
        Body.Children.Add(new TextBlock { Text = $"Peerwave {App.Host.Updates.Current}", Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] });
        Body.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 8, 0, 12),
            Text = "A BitTorrent client for Windows 11 with a VPN tunnel of its own. It is an independent project, not affiliated with qBittorrent or any VPN provider. The BitTorrent engine is a modified copy of MonoTorrent, under the MIT licence. WireGuard is a registered trademark of Jason A. Donenfeld, and OpenVPN of OpenVPN Inc.",
        });
        Body.Children.Add(new HyperlinkButton { Content = "IP Geolocation by DB-IP", NavigateUri = new Uri("https://db-ip.com"), Padding = new(0), Margin = new(0, 0, 0, 12) });
        Switch("Look for new versions", "Asks GitHub once a day, over the same connection as your torrents. Nothing is downloaded or installed.", s => s.CheckForUpdates, (s, v) => s.CheckForUpdates = v);
        Act("Check for updates", App.Host.Updates.Available is { } known ? $"Peerwave {known.Version} is available." : null, "Check now", async () =>
        {
            if (await App.Host.Updates.CheckAsync() is not { } release)
                await App.Window.TellAsync("Peerwave is up to date", $"{App.Host.Updates.Current} is the latest version.");
            else if (await App.Window.ConfirmAsync($"Peerwave {release.Version} is available", $"You have {App.Host.Updates.Current}. The release page opens in your browser, where you can download it.", "Open page"))
                Interop.OpenWeb(release.Page);
            Again();
        });
        Act("Data folder", App.Host.DataDirectory, "Open", () => { Interop.OpenContent(App.Host.DataDirectory); return Task.CompletedTask; });
    }
}
