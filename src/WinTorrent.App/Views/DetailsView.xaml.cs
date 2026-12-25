using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinTorrent.App.Controls;
using WinTorrent.Core.Session;
using WinUI.TableView;

namespace WinTorrent.App.Views;

public sealed record TrackerRow(TrackerInfo T)
{
    public string Url => T.Url;
    public int Tier => T.Tier + 1;
    public string Status => T.Status;
    public string Seeds => T.Seeds < 0 ? "" : T.Seeds.ToString();
    public string Peers => T.Leeches < 0 ? "" : T.Leeches.ToString();
    public string Downloads => T.Downloads < 0 ? "" : T.Downloads.ToString();
    public string Next => T.NextAnnounce is { } n && n > TimeSpan.Zero ? Format.Time(TimeSpan.FromSeconds(Math.Floor(n.TotalSeconds))) : "";
    public string Message => T.Message;
}

public sealed record PeerLine(PeerRow P)
{
    public string Address => P.Address;
    public int Port => P.Port;
    public string Country => P.CountryName;
    public string HostName => P.HostName;
    public string Client => P.Client;
    public string Connection => P.Connection;
    public string Flags => P.Flags;
    public string Progress => Format.Percent(P.Progress);
    public double ProgressValue => P.Progress;
    public string Down => Format.Speed(P.DownloadSpeed);
    public long DownValue => P.DownloadSpeed;
    public string Up => Format.Speed(P.UploadSpeed);
    public long UpValue => P.UploadSpeed;
    public string Downloaded => Format.Size(P.Downloaded);
    public long DownloadedValue => P.Downloaded;
    public string Uploaded => Format.Size(P.Uploaded);
    public long UploadedValue => P.Uploaded;
}

public sealed partial class DetailsView : UserControl
{
    readonly TextBlock[] values;
    readonly PieceBar pieces = new() { Height = 14 };
    readonly TextBlock piecesText = new();
    readonly ScrollViewer general;
    readonly ObservableCollection<TrackerRow> trackers = [];
    readonly ObservableCollection<PeerLine> peers = [];
    readonly ObservableCollection<string> seeds = [];
    readonly Grid trackerPage = new(), peerPage = new();
    readonly ListView seedPage;
    readonly FileTree files = new();
    readonly SpeedChart chart = new();
    static readonly string[] Labels =
    [
        "Time active", "Downloaded", "Download speed", "Download limit", "Ratio", "Time left", "Uploaded", "Upload speed", "Upload limit", "Connections", "Seeds", "Peers", "Total size", "Pieces", "Discarded",
        "Added", "Finished", "Created", "Created by", "Private", "Save path", "Info hash v1", "Info hash v2", "Comment",
    ];
    string? id;
    bool busy;

    public DetailsView()
    {
        InitializeComponent();
        values = [.. Labels.Select(_ => new TextBlock { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap })];
        general = new ScrollViewer { Content = BuildGeneral() };
        var trackerTable = Lists.Table(trackers, ("Address", "Url", null, 380, false), ("Tier", "Tier", null, 60, true), ("Status", "Status", null, 150, false), ("Seeds", "Seeds", null, 70, true), ("Peers", "Peers", null, 70, true),
            ("Downloads", "Downloads", null, 100, true), ("Next contact", "Next", null, 110, true), ("Message", "Message", null, 300, false));
        AddMenu(trackerTable, () =>
        [
            ("Add trackers…", () => _ = AddTrackersAsync(), true), ("Copy address", () => TorrentsPage.Copy(string.Join(Environment.NewLine, trackerTable.SelectedItems.OfType<TrackerRow>().Select(t => t.Url))), trackerTable.SelectedItems.Count > 0),
            ("Contact now", () => _ = App.Host.Session.ReannounceAsync(id!), true),
            ("Remove", () => _ = App.Window.TryAsync(() => App.Host.Session.RemoveTrackersAsync(id!, [.. trackerTable.SelectedItems.OfType<TrackerRow>().Select(t => t.Url)])), trackerTable.SelectedItems.Count > 0),
        ]);
        trackerPage.Children.Add(trackerTable);
        var peerTable = Lists.Table(peers, ("Address", "Address", null, 200, false), ("Port", "Port", null, 70, true), ("Host name", "HostName", null, 200, false), ("Country", "Country", null, 140, false), ("App", "Client", null, 180, false), ("Connection", "Connection", null, 100, false), ("Flags", "Flags", null, 90, false),
            ("Progress", "Progress", "ProgressValue", 90, true), ("Down speed", "Down", "DownValue", 110, true), ("Up speed", "Up", "UpValue", 110, true), ("Downloaded", "Downloaded", "DownloadedValue", 110, true), ("Uploaded", "Uploaded", "UploadedValue", 110, true));
        AddMenu(peerTable, () =>
        [
            ("Add peers…", () => _ = AddPeersAsync(), true), ("Copy address", () => TorrentsPage.Copy(string.Join(Environment.NewLine, peerTable.SelectedItems.OfType<PeerLine>().Select(p => $"{p.Address}:{p.Port}"))), peerTable.SelectedItems.Count > 0),
            ("Ban permanently", () => { foreach (var p in peerTable.SelectedItems.OfType<PeerLine>()) App.Host.Session.BanPeer(p.Address); }, peerTable.SelectedItems.Count > 0),
        ]);
        peerPage.Children.Add(peerTable);
        seedPage = new ListView { ItemsSource = seeds, SelectionMode = ListViewSelectionMode.None, Header = new TextBlock { Text = "Web servers that also offer this content. They come from the torrent file.", Style = (Style)Application.Current.Resources["Dim"], Margin = new(12, 0, 0, 8) } };
        Tabs.SelectedItem = Tabs.Items[0];
    }

    static void AddMenu(TableView table, Func<IReadOnlyList<(string, Action, bool)>> entries)
    {
        Lists.Menu(table, (menu, _) =>
        {
            foreach (var (text, run, enabled) in entries())
            {
                var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
                item.Click += (_, _) => run();
                menu.Items.Add(item);
            }
        });
    }

    Grid BuildGeneral()
    {
        var grid = new Grid { ColumnSpacing = 24, RowSpacing = 6, Padding = new(12, 4, 12, 8) };
        for (var i = 0; i < 3; i++)
        {
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new());
        }
        void Place(FrameworkElement element, int row, int column, int span = 1)
        {
            while (grid.RowDefinitions.Count <= row)
                grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            Grid.SetColumnSpan(element, span);
            grid.Children.Add(element);
        }
        TextBlock Label(string text) => new() { Text = text, Style = (Style)Application.Current.Resources["Muted"] };
        Place(Label("Progress"), 0, 0);
        var bar = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new(), new() { Width = GridLength.Auto } } };
        bar.Children.Add(pieces);
        Grid.SetColumn(piecesText, 1);
        bar.Children.Add(piecesText);
        Place(bar, 0, 1, 5);
        var place = 0;
        for (var i = 0; i < Labels.Length; i++)
        {
            var wide = i >= 20;
            var row = wide ? 8 + i - 20 : 1 + place / 3;
            var column = wide ? 0 : place++ % 3 * 2;
            Place(Label(Labels[i]), row, column);
            Place(values[i], row, column + 1, wide ? 5 : 1);
        }
        return grid;
    }

    public void Show(string? torrent)
    {
        if (id == torrent)
            return;
        id = torrent;
        trackers.Clear();
        peers.Clear();
        seeds.Clear();
        files.Show(torrent);
        Refresh();
    }

    void OnTab(SelectorBar sender, SelectorBarSelectionChangedEventArgs e) => Refresh();

    public async void Refresh()
    {
        var tab = Tabs.Items.IndexOf(Tabs.SelectedItem);
        var torrent = id is null ? null : App.Host.Session.Find(id);
        object? page = tab == 5 ? chart : torrent is null ? null : tab switch { 0 => general, 1 => trackerPage, 2 => peerPage, 3 => seedPage, _ => files };
        if (!ReferenceEquals(Holder.Content, page))
            Holder.Content = page;
        Hint.Visibility = page is null ? Visibility.Visible : Visibility.Collapsed;
        if (tab == 5)
            chart.Draw();
        if (torrent is null || busy || Visibility == Visibility.Collapsed)
            return;
        busy = true;
        try
        {
            var session = App.Host.Session;
            switch (tab)
            {
                case 0: ShowGeneral(torrent); break;
                case 1: Lists.Sync(trackers, [.. session.GetTrackers(torrent.Id).Select(t => new TrackerRow(t))], t => t.Url); break;
                case 2:
                    var found = (await session.GetPeersAsync(torrent.Id)).Select(p => new PeerLine(p)).DistinctBy(p => (p.Address, p.Port)).ToList();
                    if (id == torrent.Id)
                        Lists.Sync(peers, found, p => (p.Address, p.Port));
                    break;
                case 3: Lists.Sync(seeds, session.GetWebSeeds(torrent.Id), s => s); break;
                case 4: await files.RefreshAsync(); break;
            }
        }
        catch (KeyNotFoundException)
        {
            // Removed while we were looking.
        }
        finally
        {
            busy = false;
        }
    }

    void ShowGeneral(TorrentSnapshot t)
    {
        pieces.Set(App.Host.Session.GetPieces(t.Id));
        piecesText.Text = Format.Percent(t.Progress);
        string[] text =
        [
            Format.Time(t.ActiveTime) + (t.SeedingTime > TimeSpan.Zero ? $" (seeding {Format.Time(t.SeedingTime)})" : ""), $"{Format.Size(t.Downloaded)} ({Format.Size(t.SessionDownloaded)} this session)", Format.Speed(t.DownloadSpeed, false),
            Format.Limit(t.DownloadLimit), Format.Ratio(t.Ratio), t.IsComplete ? "Done" : t.Eta is null ? "Unknown" : Format.Time(t.Eta), $"{Format.Size(t.Uploaded)} ({Format.Size(t.SessionUploaded)} this session)", Format.Speed(t.UploadSpeed, false),
            Format.Limit(t.UploadLimit), t.Connections.ToString(), Format.Counted(t.Seeds, t.SwarmSeeds), Format.Counted(t.Leeches, t.SwarmLeeches), t.HasMetadata ? Format.Size(t.TotalSize) : "Not known yet",
            t.HasMetadata ? $"{t.PiecesHave} of {t.PieceCount}, {Format.Size(t.PieceSize)} each" : "Not known yet", Format.Size(t.HashFails * (long)t.PieceSize), Format.Date(t.AddedOn), t.CompletedOn is null ? "Not yet" : Format.Date(t.CompletedOn),
            t.CreatedOn is { } created ? created.ToLocalTime().ToString("g") : "Not stated", t.CreatedBy.Length > 0 ? t.CreatedBy : "Not stated", t.Private ? "Yes" : "No", t.IncompletePath is { } temporary && !t.IsComplete ? $"{t.SavePath} (now in {temporary})" : t.SavePath,
            t.HashV1 ?? "None", t.HashV2 ?? "None", t.Error is { Length: > 0 } error ? $"{t.Comment}\nProblem: {error}".Trim() : t.Comment,
        ];
        for (var i = 0; i < text.Length; i++)
            if (values[i].Text != text[i])
                values[i].Text = text[i];
    }

    async Task AddTrackersAsync()
    {
        if (id is { } torrent && await App.Window.AskAsync("Add trackers", "Tracker addresses, one per line", "", "Add", multiline: true) is { } text)
            await App.Window.TryAsync(() => App.Host.Session.AddTrackersAsync(torrent, text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
    }

    async Task AddPeersAsync()
    {
        if (id is { } torrent && await App.Window.AskAsync("Add peers", "Address and port, one per line, such as 203.0.113.5:6881", "", "Add", multiline: true) is { } text)
            await App.Window.TryAsync(async () =>
            {
                if (await App.Host.Session.AddPeersAsync(torrent, text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) == 0)
                    throw new ArgumentException("None of those are valid addresses with a port.");
            });
    }
}

/// <summary>Which parts of the torrent are here, drawn from left to right.</summary>
public sealed partial class PieceBar : Grid
{
    readonly Canvas canvas = new();
    byte[] pieces = [];

    public PieceBar()
    {
        CornerRadius = new(4);
        Children.Add(canvas);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, "Pieces downloaded");
        SizeChanged += (_, _) => Draw();
        ActualThemeChanged += (_, _) => Draw();
    }

    public void Set(byte[] next)
    {
        if (next.AsSpan().SequenceEqual(pieces))
            return;
        pieces = next;
        Draw();
    }

    void Draw()
    {
        Background = App.Brush("ControlFillColorTertiaryBrush");
        canvas.Children.Clear();
        var width = (int)ActualWidth;
        if (width <= 0 || pieces.Length == 0)
            return;
        var fill = App.Brush("AccentFillColorDefaultBrush");
        // One share per pixel, with neighbouring pixels of equal strength merged into one rectangle.
        double Share(int x)
        {
            int from = (int)((long)x * pieces.Length / width), to = Math.Max(from + 1, (int)((long)(x + 1) * pieces.Length / width));
            var have = 0;
            for (var i = from; i < to; i++)
                have += pieces[i] == 2 ? 1 : 0;
            return Math.Round((double)have / (to - from), 1);
        }
        for (var x = 0; x < width;)
        {
            var share = Share(x);
            var end = x + 1;
            while (end < width && Share(end) == share)
                end++;
            if (share > 0)
            {
                var part = new Microsoft.UI.Xaml.Shapes.Rectangle { Width = end - x, Height = ActualHeight, Fill = fill, Opacity = 0.25 + 0.75 * share };
                Canvas.SetLeft(part, x);
                canvas.Children.Add(part);
            }
            x = end;
        }
    }
}
