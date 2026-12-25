using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using WinTorrent.App.Controls;
using WinTorrent.Core;
using WinTorrent.Core.Search;
using WinUI.TableView;

namespace WinTorrent.App.Views;

public sealed record ResultRow(SearchResult R)
{
    public string Name => R.Name;
    public string Size => Format.Size(R.Size);
    public long SizeValue => R.Size;
    public string Seeds => R.Seeds < 0 ? "" : R.Seeds.ToString();
    public int SeedsValue => R.Seeds;
    public string Leeches => R.Leeches < 0 ? "" : R.Leeches.ToString();
    public int LeechesValue => R.Leeches;
    public string Source => R.Source;
    public string Published => R.Published?.LocalDateTime.ToString("d") ?? "";
    public long PublishedValue => R.Published?.Ticks ?? 0;
}

public sealed partial class SearchPage : Page
{
    readonly ObservableCollection<ResultRow> results = [];
    readonly TableView table;
    CancellationTokenSource? running;

    public SearchPage()
    {
        InitializeComponent();
        table = Lists.Table(results, ("Name", "Name", null, 520, false), ("Size", "Size", "SizeValue", 100, true), ("Seeds", "Seeds", "SeedsValue", 80, true), ("Peers", "Leeches", "LeechesValue", 80, true), ("Published", "Published", "PublishedValue", 110, false), ("Source", "Source", null, 160, false));
        table.RowDoubleTapped += (_, e) => { if (e.Item is ResultRow row) _ = DownloadAsync([row]); };
        Holder.Children.Insert(0, table);
        foreach (var category in SearchService.Categories.Keys)
            Category.Items.Add(new ComboBoxItem { Content = category switch { "all" => "Everything", "tv" => "TV", _ => char.ToUpperInvariant(category[0]) + category[1..] }, Tag = category });
        Category.SelectedIndex = 0;
        Loaded += (_, _) => FillSources();
    }

    void FillSources()
    {
        var search = App.Host.Search;
        Source.Items.Clear();
        Source.Items.Add(new ComboBoxItem { Content = "All sources", Tag = null });
        foreach (var indexer in App.Host.Settings.Indexers.Where(i => i.Enabled))
            Source.Items.Add(new ComboBoxItem { Content = indexer.Name, Tag = SearchService.IndexerId(indexer) });
        foreach (var plugin in search.Plugins.Where(p => p.Problem is null))
            Source.Items.Add(new ComboBoxItem { Content = plugin.Name, Tag = plugin.Id });
        Source.SelectedIndex = 0;
        var none = Source.Items.Count == 1;
        Go.IsEnabled = !none;
        Empty.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        (EmptyTitle.Text, EmptyText.Text) = none
            ? ("Add a source first", "WinTorrent searches the indexers and plugins you choose. Connect Jackett or Prowlarr with a Torznab address, or install a search plugin, under “Manage sources”.")
            : ("Search your sources", "Results from every source you have added show up together here.");
    }

    void OnKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter && Go.IsEnabled)
            OnGo(sender, e);
    }

    async void OnGo(object sender, RoutedEventArgs e)
    {
        if (running is { } active)
        {
            await active.CancelAsync();
            return;
        }
        var words = Query.Text.Trim();
        if (words.Length == 0)
            return;
        results.Clear();
        Empty.Visibility = Visibility.Collapsed;
        running = new CancellationTokenSource();
        Go.Content = "Stop";
        var problems = new List<string>();
        try
        {
            var source = (string?)((ComboBoxItem)Source.SelectedItem).Tag;
            await foreach (var result in App.Host.Search.SearchAsync(words, (string)((ComboBoxItem)Category.SelectedItem).Tag, source is null ? null : [source], p => { lock (problems) problems.Add(p); }, running.Token))
            {
                results.Add(new ResultRow(result));
                State.Text = $"Searching. {Format.Count(results.Count, "result", "results")} so far";
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            running.Dispose();
            running = null;
            Go.Content = "Search";
        }
        lock (problems)
            State.Text = string.Join("  ", (string[])[Format.Count(results.Count, "result", "results"), .. problems]);
        if (results.Count == 0)
            (Empty.Visibility, EmptyTitle.Text, EmptyText.Text) = (Visibility.Visible, "Nothing found", problems.Count > 0 ? "Some sources had problems. See below." : "Try fewer or different words.");
    }

    void OnDownload(object sender, RoutedEventArgs e) => _ = DownloadAsync([.. table.SelectedItems.OfType<ResultRow>()]);

    async Task DownloadAsync(List<ResultRow> rows)
    {
        foreach (var row in rows)
            await App.Window.TryAsync(async () =>
            {
                State.Text = $"Adding \"{row.Name}\"";
                await App.Host.Search.AddAsync(row.R);
                State.Text = $"Added \"{row.Name}\"";
            }, "This result could not be added");
    }

    void OnPage(object sender, RoutedEventArgs e)
    {
        if (table.SelectedItems.OfType<ResultRow>().FirstOrDefault() is { R.Page.Length: > 0 } row)
            Interop.OpenWeb(row.R.Page);
    }

    async void OnSources(object sender, RoutedEventArgs e)
    {
        var list = new StackPanel { Spacing = 8, Width = 480 };
        var dialog = new ContentDialog { Title = "Search sources", CloseButtonText = "Done", Content = new ScrollViewer { Content = list, MaxHeight = 520 } };
        string? next = null;
        void Row(string title, string detail, string id, Action<bool>? toggle, bool on)
        {
            var remove = new Button { Content = "Remove", VerticalAlignment = VerticalAlignment.Center };
            remove.Click += (_, _) => { next = "remove:" + id; dialog.Hide(); };
            var enabled = new CheckBox { IsChecked = on, IsEnabled = toggle is not null, MinWidth = 0 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(enabled, "Use " + title);
            enabled.Click += (_, _) => toggle?.Invoke(enabled.IsChecked == true);
            var text = new StackPanel { Children = { new TextBlock { Text = title }, Ui.Dim(detail) }, VerticalAlignment = VerticalAlignment.Center };
            var row = new Grid { ColumnSpacing = 8, ColumnDefinitions = { new() { Width = GridLength.Auto }, new(), new() { Width = GridLength.Auto } } };
            Grid.SetColumn(text, 1);
            Grid.SetColumn(remove, 2);
            foreach (var child in (UIElement[])[enabled, text, remove])
                row.Children.Add(child);
            list.Children.Add(row);
        }
        foreach (var indexer in App.Host.Settings.Indexers)
            Row(indexer.Name, indexer.Url, "i" + indexer.Name, on => Change(s => s.Indexers.First(i => i.Name == indexer.Name).Enabled = on), indexer.Enabled);
        foreach (var plugin in App.Host.Search.Plugins)
            Row($"{plugin.Name} {plugin.Version}", plugin.Problem ?? plugin.Url, "p" + plugin.Id, plugin.Problem is null ? on => Change(s => { s.DisabledSearchPlugins.Remove(plugin.Id); if (!on) s.DisabledSearchPlugins.Add(plugin.Id); }) : null, !App.Host.Settings.DisabledSearchPlugins.Contains(plugin.Id));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new(0, 12, 0, 0) };
        foreach (var (text, step) in ((string, string)[])[("Add Torznab indexer", "indexer"), ("Install plugin from file", "file"), ("Install from web", "web")])
        {
            var button = new Button { Content = text };
            button.Click += (_, _) => { next = step; dialog.Hide(); };
            buttons.Children.Add(button);
        }
        list.Children.Add(buttons);
        if (App.Host.Search.FindPython() is null)
            list.Children.Add(Ui.Dim("Plugins need Python 3, which was not found on this computer. Torznab indexers work without it."));
        await App.Window.ShowAsync(dialog);

        switch (next)
        {
            case null: FillSources(); return;
            case "indexer": await AddIndexerAsync(); break;
            case "file": if (await Interop.PickFileAsync(App.Window, ".py") is { } path) await InstallAsync(path); break;
            case "web": if (await App.Window.AskAsync("Install plugin", "Web address of the .py file", "https://", "Continue") is { } url) await InstallAsync(url); break;
            case ['r', .., _] when next.StartsWith("remove:i"): await ChangeAsync(s => s.Indexers.RemoveAll(i => i.Name == next[8..])); break;
            default: App.Host.Search.RemovePlugin(next[8..]); break;
        }
        OnSources(sender, e);
    }

    static async Task InstallAsync(string source)
    {
        if (await App.Window.ConfirmAsync("Install this search plugin?", $"{source}\n\nA plugin is a program that runs with your rights and can read your files. Its web traffic goes through the same connection as your torrents. Only install plugins you trust.", "Install"))
            await App.Window.TryAsync(() => App.Host.Search.InstallPluginAsync(source), "The plugin was not installed");
    }

    static async Task AddIndexerAsync()
    {
        var name = new TextBox { Header = "Name" };
        var url = new TextBox { Header = "Torznab address", PlaceholderText = "http://127.0.0.1:9117/api/v2.0/indexers/all/results/torznab/api" };
        var key = new PasswordBox { Header = "API key" };
        var note = Ui.Dim("An address on this computer or your home network is reached directly. Anything else goes through the torrent connection.");
        var dialog = new ContentDialog { Title = "Add a Torznab indexer", PrimaryButtonText = "Add", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary, Content = new StackPanel { Spacing = 12, Width = 460, Children = { name, url, key, note } } };
        if (await App.Window.ShowAsync(dialog) != ContentDialogResult.Primary)
            return;
        if (name.Text.Trim().Length == 0 || !Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            await App.Window.TellAsync("The indexer was not added", "It needs a name and a full web address.");
            return;
        }
        await ChangeAsync(s =>
        {
            s.Indexers.RemoveAll(i => i.Name == name.Text.Trim());
            s.Indexers.Add(new TorznabIndexer { Name = name.Text.Trim(), Url = url.Text.Trim(), ApiKey = key.Password });
        });
    }

    static void Change(Action<AppSettings> change) => _ = ChangeAsync(change);

    static async Task ChangeAsync(Action<AppSettings> change)
    {
        var next = App.Host.Settings.Clone();
        change(next);
        await App.Host.ApplySettingsAsync(next);
    }
}
