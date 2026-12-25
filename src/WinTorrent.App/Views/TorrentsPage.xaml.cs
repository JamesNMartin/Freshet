using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using WinTorrent.App.Controls;
using WinTorrent.Core;
using WinTorrent.Core.Services;
using WinTorrent.Core.Session;
using WinUI.TableView;

namespace WinTorrent.App.Views;

public sealed partial class TorrentsPage : Page
{
    readonly Dictionary<string, TorrentRow> rows = new(StringComparer.OrdinalIgnoreCase);
    readonly ObservableCollection<TorrentRow> visible = [];
    readonly List<FilterRow> statuses = FilterRow.Statuses();
    readonly ObservableCollection<FilterRow> categories = [], tags = [], trackers = [];
    string search = "";
    string sortKey = "Added";
    bool descending = true, loading = true;

    static TorrentSession Session => App.Host.Session;

    public TorrentsPage()
    {
        InitializeComponent();
        Lists.Menu(Table, FillMenu);
        BuildColumns();
        Table.ItemsSource = visible;
        StatusList.ItemsSource = statuses;
        (CategoryList.ItemsSource, TagList.ItemsSource, TrackerList.ItemsSource) = (categories, tags, trackers);
        StatusList.SelectedIndex = 0;
        BuildFinishMenu();
        loading = false;
        Session.Updated += () => DispatcherQueue.TryEnqueue(Refresh);
        ActualThemeChanged += (_, _) =>
        {
            foreach (var row in rows.Values)
                row.Repaint();
        };
        Refresh();
    }

    // ---- Columns ----------------------------------------------------------------------------------------------

    void BuildColumns()
    {
        var s = App.Host.Settings;
        var order = s.VisibleColumns ?? [.. Column.All.Where(c => c.Shown).Select(c => c.Key)];
        Table.Columns.Clear();
        var right = new Style(typeof(TextBlock));
        right.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
        right.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(12, 0, 12, 0)));
        var left = new Style(typeof(TextBlock));
        left.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        left.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(12, 0, 12, 0)));
        foreach (var column in order.Select(k => Column.All.FirstOrDefault(c => c.Key == k)).OfType<Column>())
        {
            TableViewColumn created = column.Key switch
            {
                "Name" => new TableViewTemplateColumn { CellTemplate = (DataTemplate)Resources["NameCell"] },
                "Progress" => new TableViewTemplateColumn { CellTemplate = (DataTemplate)Resources["ProgressCell"] },
                _ => new TableViewTextColumn { Binding = new Binding { Path = new PropertyPath(column.Key), Mode = BindingMode.OneWay }, ElementStyle = column.Right ? right : left },
            };
            (created.Header, created.Tag, created.CanFilter, created.CanSort, created.MinWidth) = (column.Header, column.Key, false, true, 40);
            created.Width = new GridLength(s.ColumnWidths.GetValueOrDefault(column.Key, column.Width));
            if (column.Key == sortKey)
                created.SortDirection = descending ? SortDirection.Descending : SortDirection.Ascending;
            Table.Columns.Add(created);
        }
    }

    void OnColumns(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        foreach (var column in Column.All)
        {
            var item = new ToggleMenuFlyoutItem { Text = column.Header == "#" ? "Queue position" : column.Header, IsChecked = Table.Columns.Any(c => (string)c.Tag == column.Key), IsEnabled = column.Key != "Name" };
            item.Click += (_, _) =>
            {
                var keys = Table.Columns.Select(c => (string)c.Tag).ToList();
                if (!keys.Remove(column.Key))
                    keys.Add(column.Key);
                _ = SaveColumnsAsync(keys);
            };
            menu.Items.Add(item);
        }
        menu.ShowAt(Commands, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight });
    }

    async Task SaveColumnsAsync(List<string> keys)
    {
        KeepWidths();
        App.Host.Settings.VisibleColumns = keys;
        BuildColumns();
        await App.Host.ApplySettingsAsync(App.Host.Settings.Clone());
    }

    /// <summary>Written with the rest of the settings when the app closes.</summary>
    void KeepWidths()
    {
        foreach (var column in Table.Columns.Where(c => c.ActualWidth > 0))
            App.Host.Settings.ColumnWidths[(string)column.Tag] = Math.Round(column.ActualWidth);
    }

    void OnColumnReordered(object? sender, TableViewColumnReorderedEventArgs e) => App.Host.Settings.VisibleColumns = [.. Table.Columns.OrderBy(c => c.Order ?? int.MaxValue).Select(c => (string)c.Tag)];

    void OnSorting(object? sender, TableViewSortingEventArgs e)
    {
        e.Handled = true; // the text in a cell is not what it should be sorted by
        var key = (string)e.Column.Tag;
        (sortKey, descending) = (key, key == sortKey ? !descending : key is not ("Name" or "Queue" or "Category" or "Status"));
        foreach (var column in Table.Columns)
            column.SortDirection = (string)column.Tag == key ? descending ? SortDirection.Descending : SortDirection.Ascending : null;
        Arrange();
    }

    // ---- Refresh ----------------------------------------------------------------------------------------------

    void Refresh()
    {
        if (!App.Window.AppWindow.IsVisible && rows.Count > 0)
            return;
        var torrents = Session.Torrents;
        foreach (var torrent in torrents)
        {
            if (rows.TryGetValue(torrent.Id, out var row))
                row.Update(torrent);
            else
                rows[torrent.Id] = new TorrentRow(torrent);
        }
        if (rows.Count > torrents.Count)
            foreach (var gone in rows.Keys.Except(torrents.Select(t => t.Id)).ToList())
                rows.Remove(gone);
        UpdateFilters(torrents);
        Arrange();
        KeepWidths();
        var on = App.Host.Session.Network.IsReady;
        Blocked.IsOpen = !on && torrents.Any(t => t.IsRunning);
        Blocked.Message = App.Host.Vpn.Status.Message ?? App.Host.DescribeNetwork() + ". Nothing is sent over your own connection.";
        UpdateButtons();
        DetailsContent.Refresh();
    }

    void UpdateFilters(IReadOnlyList<TorrentSnapshot> torrents)
    {
        Sync(categories, CategoryList, [new("all", "All", "\uE8B7", _ => true), new("none", "No category", "\uE8B7", t => t.Category.Length == 0),
            .. Session.Categories.Keys.Order(StringComparer.CurrentCultureIgnoreCase).Select(c => new FilterRow("c:" + c, c, "\uE8D5", t => t.Category.Equals(c, StringComparison.OrdinalIgnoreCase) || t.Category.StartsWith(c + "/", StringComparison.OrdinalIgnoreCase), true))]);
        Sync(tags, TagList, [new("all", "All", "\uE8EC", _ => true), new("none", "No tags", "\uE8EC", t => t.Tags.Count == 0),
            .. Session.Tags.Order(StringComparer.CurrentCultureIgnoreCase).Select(tag => new FilterRow("t:" + tag, tag, "\uE8EC", t => t.Tags.Contains(tag), true))]);
        Sync(trackers, TrackerList, [new("all", "All", "\uE774", _ => true), new("none", "No tracker", "\uE774", t => t.TrackerHosts.Count == 0), new("failed", "Tracker errors", "\uE7BA", t => t.TrackerFailed),
            new("warned", "Tracker warnings", "\uE7BA", t => t.TrackerWarned), .. torrents.SelectMany(t => t.TrackerHosts).Distinct().Order().Select(h => new FilterRow("h:" + h, h, "\uE774", t => t.TrackerHosts.Contains(h)))]);
        foreach (var row in statuses.Concat(categories).Concat(tags).Concat(trackers))
            row.Recount(torrents);
    }

    void Sync(ObservableCollection<FilterRow> current, ListView list, List<FilterRow> wanted)
    {
        if (current.Select(r => r.Key).SequenceEqual(wanted.Select(r => r.Key)))
            return;
        loading = true;
        var selected = (list.SelectedItem as FilterRow)?.Key ?? "all";
        current.Clear();
        foreach (var row in wanted)
            current.Add(row);
        list.SelectedItem = current.FirstOrDefault(r => r.Key == selected) ?? current[0];
        loading = false;
    }

    /// <summary>Brings the visible list in line with the filters and the sort order, moving as few rows as possible.</summary>
    void Arrange()
    {
        var filters = ((ListView[])[StatusList, CategoryList, TagList, TrackerList]).Select(l => (l.SelectedItem as FilterRow)?.Matches).OfType<Func<TorrentSnapshot, bool>>().ToList();
        var words = search.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var by = Column.All.First(c => c.Key == sortKey).Sort;
        var kept = rows.Values.Where(r => filters.All(f => f(r.T)) && words.All(w => r.T.Name.Contains(w, StringComparison.CurrentCultureIgnoreCase)));
        var comparer = Comparer<IComparable?>.Create((a, b) => a is string x && b is string y ? StringComparer.CurrentCultureIgnoreCase.Compare(x, y) : Comparer<IComparable>.Default.Compare(a, b));
        var wanted = (descending ? kept.OrderByDescending(r => by(r.T), comparer) : kept.OrderBy(r => by(r.T), comparer)).ThenBy(r => r.T.Id).ToList();
        var keep = wanted.ToHashSet();
        for (var i = visible.Count - 1; i >= 0; i--)
            if (!keep.Contains(visible[i]))
                visible.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < visible.Count && ReferenceEquals(visible[i], wanted[i]))
                continue;
            var at = visible.IndexOf(wanted[i]);
            if (at >= 0)
                visible.Move(at, i);
            else
                visible.Insert(i, wanted[i]);
        }
        Empty.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyActions.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        (EmptyTitle.Text, EmptyText.Text) = rows.Count == 0
            ? ("No torrents yet", "Drop a torrent file here, or add one with the buttons below.")
            : ("No matches", "Nothing fits the filters and search you have chosen.");
    }

    public void SetSearch(string text)
    {
        search = text;
        Arrange();
    }

    void OnFilter(object sender, SelectionChangedEventArgs e)
    {
        if (!loading)
            Arrange();
    }

    // ---- Selection --------------------------------------------------------------------------------------------

    List<TorrentSnapshot> Selected => [.. Table.SelectedItems.OfType<TorrentRow>().Select(r => r.T)];

    void OnSelection(object sender, SelectionChangedEventArgs e)
    {
        UpdateButtons();
        DetailsContent.Show(Table.SelectedItems.OfType<TorrentRow>().LastOrDefault()?.T.Id);
    }

    void UpdateButtons()
    {
        var chosen = Selected;
        StartButton.IsEnabled = chosen.Any(t => !t.IsRunning);
        StopButton.IsEnabled = chosen.Any(t => t.IsRunning);
        RemoveButton.IsEnabled = chosen.Count > 0;
        UpButton.IsEnabled = DownButton.IsEnabled = chosen.Count > 0 && App.Host.Settings.QueueingEnabled;
    }

    static void Each(IEnumerable<TorrentSnapshot> torrents, Func<string, Task> run) => _ = App.Window.TryAsync(async () =>
    {
        foreach (var torrent in torrents)
            await run(torrent.Id);
    });

    void OnStart(object sender, RoutedEventArgs e) => Selected.ForEach(t => Session.Start(t.Id));
    void OnStop(object sender, RoutedEventArgs e) => Selected.ForEach(t => Session.Stop(t.Id));
    void OnStartAll(object sender, RoutedEventArgs e) => rows.Values.ToList().ForEach(r => Session.Start(r.T.Id));
    void OnStopAll(object sender, RoutedEventArgs e) => rows.Values.ToList().ForEach(r => Session.Stop(r.T.Id));
    void OnPauseSession(object sender, RoutedEventArgs e) => Session.SetPaused(((AppBarToggleButton)sender).IsChecked == true);
    void OnQueueUp(object sender, RoutedEventArgs e) => Session.Reorder([.. Selected.Select(t => t.Id)], QueueMove.Up);
    void OnQueueDown(object sender, RoutedEventArgs e) => Session.Reorder([.. Selected.Select(t => t.Id)], QueueMove.Down);
    void OnRemove(object sender, RoutedEventArgs e) => _ = RemoveAsync(Selected);
    void OnAddFile(object sender, RoutedEventArgs e) => _ = App.Window.PickFilesAsync();
    void OnAddLink(object sender, RoutedEventArgs e) => _ = App.Window.AddLinksAsync();
    void OnCreate(object sender, RoutedEventArgs e) => _ = App.Window.ShowAsync(new CreateDialog());
    void OnOpenVpn(object sender, RoutedEventArgs e) => App.Window.Go("vpn");
    void OnLock(object sender, RoutedEventArgs e) => _ = App.Window.LockAsync();
    void OnExit(object sender, RoutedEventArgs e) => _ = App.Window.RequestExitAsync();

    void OnPanels(object sender, RoutedEventArgs e)
    {
        var filters = FilterToggle.IsChecked == true;
        FilterColumn.Width = new GridLength(filters ? 216 : 0);
        FilterPanel.Visibility = filters ? Visibility.Visible : Visibility.Collapsed;
        var details = DetailsToggle.IsChecked == true;
        DetailsRow.Height = new GridLength(details ? 290 : 0);
        Details.Visibility = Splitter.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
    }

    static async Task RemoveAsync(List<TorrentSnapshot> torrents)
    {
        if (torrents.Count == 0)
            return;
        var files = new CheckBox { Content = "Also delete the downloaded files. This cannot be undone." };
        if (App.Host.Settings.ConfirmRemove)
        {
            var text = torrents.Count == 1 ? torrents[0].Name : $"{torrents.Count} torrents";
            var panel = new StackPanel { Spacing = 12, Children = { new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, files } };
            var dialog = new ContentDialog { Title = torrents.Count == 1 ? "Remove this torrent?" : "Remove these torrents?", Content = panel, PrimaryButtonText = "Remove", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
            if (await App.Window.ShowAsync(dialog) != ContentDialogResult.Primary)
                return;
        }
        Each(torrents, id => Session.RemoveAsync(id, files.IsChecked == true));
    }

    void OnKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Delete)
            _ = RemoveAsync(Selected);
        else if (e.Key == Windows.System.VirtualKey.F2 && Selected is [var only])
            _ = RenameAsync(only);
    }

    void OnDoubleTapped(object? sender, TableViewRowDoubleTappedEventArgs e)
    {
        if (e.Item is not TorrentRow { T: var t })
            return;
        switch (t.IsComplete ? App.Host.Settings.DoubleClickCompleted : App.Host.Settings.DoubleClick)
        {
            case DoubleClickAction.StartOrStop when t.IsRunning: Session.Stop(t.Id); break;
            case DoubleClickAction.StartOrStop: Session.Start(t.Id); break;
            case DoubleClickAction.OpenFolder: Interop.Reveal(t.ContentPath); break;
            case DoubleClickAction.ShowOptions: _ = App.Window.ShowAsync(new LimitsDialog([t])); break;
        }
    }

    static async Task RenameAsync(TorrentSnapshot t)
    {
        if (await App.Window.AskAsync("Rename torrent", "Name shown in the list", t.Name, "Rename") is { } name)
            await Session.RenameAsync(t.Id, name);
    }

    // ---- Menus ------------------------------------------------------------------------------------------------

    static MenuFlyoutItem Item(string text, string? glyph, Action run, bool enabled = true)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
        if (glyph is not null)
            item.Icon = new FontIcon { Glyph = glyph };
        item.Click += (_, _) => run();
        return item;
    }

    static ToggleMenuFlyoutItem Toggle(string text, bool value, Action<bool> set)
    {
        var item = new ToggleMenuFlyoutItem { Text = text, IsChecked = value };
        item.Click += (_, _) => set(item.IsChecked);
        return item;
    }

    void FillMenu(MenuFlyout menu, object? item)
    {
        if (item is not TorrentRow row)
            return;
        var s = Selected;
        if (!s.Exists(t => t.Id == row.T.Id))
            s = [row.T];
        var one = s.Count == 1 ? s[0] : null;
        var first = s[0];
        void Add(MenuFlyoutItemBase item) => menu.Items.Add(item);
        Add(Item("Start", "\uE768", () => s.ForEach(t => Session.Start(t.Id)), s.Exists(t => !t.IsRunning)));
        Add(Item("Stop", "\uE769", () => s.ForEach(t => Session.Stop(t.Id)), s.Exists(t => t.IsRunning)));
        Add(Item("Force start", "\uEB9D", () => s.ForEach(t => Session.Start(t.Id, force: true)), s.Exists(t => !t.Forced)));
        Add(new MenuFlyoutSeparator());
        Add(Item("Open", "\uE8E5", () => Interop.OpenContent(first.ContentPath), one is { HasMetadata: true }));
        Add(Item("Show in folder", "\uE838", () => Interop.Reveal(first.ContentPath), one is not null));
        Add(Item("Move to…", "\uE8DE", async () =>
        {
            if (await Interop.PickFolderAsync(App.Window) is { } folder)
                Each(s, id => Session.SetLocationAsync(id, folder));
        }));
        Add(Item("Rename", "\uE8AC", () => _ = RenameAsync(first), one is not null));
        Add(new MenuFlyoutSeparator());

        var category = new MenuFlyoutSubItem { Text = "Category", Icon = new FontIcon { Glyph = "\uE8D5" } };
        category.Items.Add(Item("New category…", "\uE710", async () => { if (await CategoryDialog.EditAsync(null) is { } name) Each(s, id => Session.AssignCategoryAsync(id, name)); }));
        category.Items.Add(Item("None", null, () => Each(s, id => Session.AssignCategoryAsync(id, ""))));
        foreach (var name in Session.Categories.Keys.Order())
            category.Items.Add(Toggle(name, s.TrueForAll(t => t.Category.Equals(name, StringComparison.OrdinalIgnoreCase)), _ => Each(s, id => Session.AssignCategoryAsync(id, name))));
        Add(category);
        var tagMenu = new MenuFlyoutSubItem { Text = "Tags", Icon = new FontIcon { Glyph = "\uE8EC" } };
        tagMenu.Items.Add(Item("New tag…", "\uE710", async () =>
        {
            if (await App.Window.AskAsync("New tag", "Name", "", "Add") is { } tag)
                s.ForEach(t => Session.SetTag(t.Id, tag, true));
        }));
        foreach (var tag in Session.Tags.Order())
            tagMenu.Items.Add(Toggle(tag, s.TrueForAll(t => t.Tags.Contains(tag)), on => s.ForEach(t => Session.SetTag(t.Id, tag, on))));
        Add(tagMenu);
        var queue = new MenuFlyoutSubItem { Text = "Queue", IsEnabled = App.Host.Settings.QueueingEnabled, Icon = new FontIcon { Glyph = "\uE8CB" } };
        foreach (var (text, move) in ((string, QueueMove)[])[("Move to top", QueueMove.Top), ("Move up", QueueMove.Up), ("Move down", QueueMove.Down), ("Move to bottom", QueueMove.Bottom)])
            queue.Items.Add(Item(text, null, () => Session.Reorder([.. s.Select(t => t.Id)], move)));
        Add(queue);
        Add(Item("Limits…", "\uE9E9", () => _ = App.Window.ShowAsync(new LimitsDialog(s))));
        Add(new MenuFlyoutSeparator());

        var more = new MenuFlyoutSubItem { Text = "More options" };
        more.Items.Add(Toggle("Download in order", first.Sequential, on => Each(s, id => Session.SetOrderAsync(id, on, null))));
        more.Items.Add(Toggle("First and last pieces first", first.EdgesFirst, on => Each(s, id => Session.SetOrderAsync(id, null, on))));
        more.Items.Add(Toggle("Super seeding", first.SuperSeeding, on => Each(s, id => Session.SetSuperSeedingAsync(id, on))));
        more.Items.Add(Toggle("Manage location automatically", first.AutoManaged, on => Each(s, id => Session.SetAutoManagedAsync(id, on))));
        more.Items.Add(new MenuFlyoutSeparator());
        more.Items.Add(Item("Check files again", null, () => Each(s, Session.RecheckAsync)));
        more.Items.Add(Item("Ask trackers for peers", null, () => Each(s, Session.ReannounceAsync)));
        more.Items.Add(Item("Edit comment…", null, async () =>
        {
            if (await App.Window.AskAsync("Comment", "Comment", first.Comment, "Save", multiline: true) is { } comment)
                Each(s, id => Session.SetCommentAsync(id, comment));
        }));
        Add(more);
        var copy = new MenuFlyoutSubItem { Text = "Copy", Icon = new FontIcon { Glyph = "\uE8C8" } };
        foreach (var (text, get) in ((string, Func<TorrentSnapshot, string>)[])[("Name", t => t.Name), ("Magnet link", t => t.Magnet), ("Info hash", t => t.HashV1 ?? t.Id), ("Info hash v2", t => t.HashV2 ?? ""), ("Comment", t => t.Comment)])
            copy.Items.Add(Item(text, null, () => Copy(string.Join(Environment.NewLine, s.Select(get)))));
        Add(copy);
        Add(Item("Export torrent file…", "\uE792", () => _ = ExportAsync(s), s.TrueForAll(t => t.HasMetadata)));
        Add(new MenuFlyoutSeparator());
        Add(Item("Remove", "\uE74D", () => _ = RemoveAsync(s)));
    }

    public static void Copy(string text)
    {
        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
    }

    static Task ExportAsync(List<TorrentSnapshot> torrents) => App.Window.TryAsync(async () =>
    {
        if (torrents.Count == 1)
        {
            if (await Interop.PickSaveAsync(App.Window, torrents[0].Name, "Torrent file", ".torrent") is { } path)
                await File.WriteAllBytesAsync(path, Session.Export(torrents[0].Id));
        }
        else if (await Interop.PickFolderAsync(App.Window) is { } folder)
        {
            foreach (var t in torrents)
                await File.WriteAllBytesAsync(Path.Combine(folder, string.Concat(t.Name.Split(Path.GetInvalidFileNameChars())) + $" [{t.Id[..6]}].torrent"), Session.Export(t.Id));
        }
    });

    void OnCategoryMenu(UIElement sender, ContextRequestedEventArgs e)
    {
        var row = (e.OriginalSource as FrameworkElement)?.DataContext as FilterRow;
        var menu = new MenuFlyout { Items = { Item("New category…", "\uE710", () => _ = CategoryDialog.EditAsync(null)) } };
        if (row is { Custom: true })
        {
            menu.Items.Add(Item("Edit…", "\uE70F", () => _ = CategoryDialog.EditAsync(row.Label)));
            menu.Items.Add(Item("Remove category", "\uE74D", () => Session.RemoveCategory(row.Label)));
        }
        menu.ShowAt((FrameworkElement)e.OriginalSource);
        e.Handled = true;
    }

    void OnTagMenu(UIElement sender, ContextRequestedEventArgs e)
    {
        var row = (e.OriginalSource as FrameworkElement)?.DataContext as FilterRow;
        var menu = new MenuFlyout { Items = { Item("New tag…", "\uE710", async () => { if (await App.Window.AskAsync("New tag", "Name", "", "Add") is { } tag) Session.CreateTag(tag); }) } };
        if (row is { Custom: true })
            menu.Items.Add(Item("Remove tag", "\uE74D", () => Session.DeleteTag(row.Label)));
        menu.ShowAt((FrameworkElement)e.OriginalSource);
        e.Handled = true;
    }

    void BuildFinishMenu()
    {
        foreach (var (text, action) in ((string, FinishAction)[])[("Do nothing", FinishAction.None), ("Exit WinTorrent", FinishAction.Exit), ("Sleep", FinishAction.Sleep), ("Hibernate", FinishAction.Hibernate), ("Shut down", FinishAction.ShutDown), ("Restart the computer", FinishAction.Restart)])
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "finish", IsChecked = action == FinishAction.None };
            item.Click += (_, _) => App.WhenFinished = action;
            FinishMenu.Items.Add(item);
        }
    }

    async void OnStatistics(object sender, RoutedEventArgs e)
    {
        var t = Session.Totals;
        var ratio = t.TotalDownloaded > 0 ? Format.Ratio((double)t.TotalUploaded / t.TotalDownloaded) : "";
        await App.Window.TellAsync("Statistics", $"""
            All time
            Downloaded: {Format.Size(t.TotalDownloaded)}
            Uploaded: {Format.Size(t.TotalUploaded)}
            Ratio: {ratio}

            This session
            Downloaded: {Format.Size(t.SessionDownloaded)}
            Uploaded: {Format.Size(t.SessionUploaded)}
            Connected peers: {t.Connections}
            DHT nodes: {t.DhtNodes}
            Read from disk: {Format.Size(t.DiskRead)}
            Written to disk: {Format.Size(t.DiskWrite)}
            """);
    }
}
