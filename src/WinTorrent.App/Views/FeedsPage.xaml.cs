using System.Net;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using WinTorrent.Core;
using WinTorrent.Core.Rss;

namespace WinTorrent.App.Views;

public sealed partial class FeedsPage : Page
{
    static RssService Rss => App.Host.Rss;
    string path = "";
    bool filling;

    public FeedsPage()
    {
        InitializeComponent();
        Rss.Changed += () => DispatcherQueue.TryEnqueue(Fill);
        Loaded += (_, _) => Fill();
        Fill();
    }

    void Fill()
    {
        Off.IsOpen = !App.Host.Settings.RssEnabled;
        filling = true;
        Tree.RootNodes.Clear();
        var nodes = new Dictionary<string, TreeViewNode>(StringComparer.OrdinalIgnoreCase);
        TreeViewNode Node(string at, string label)
        {
            var node = new TreeViewNode { Content = new FeedLabel(at, label), IsExpanded = true };
            nodes[at] = node;
            var cut = at.LastIndexOf('\\');
            (cut > 0 && nodes.TryGetValue(at[..cut], out var parent) ? parent.Children : Tree.RootNodes).Add(node);
            return node;
        }
        Node("", $"All articles{Unread(Rss.Feeds.Sum(f => f.Unread))}");
        foreach (var folder in Rss.Folders.Order())
            Node(folder, folder[(folder.LastIndexOf('\\') + 1)..]);
        foreach (var feed in Rss.Feeds.OrderBy(f => f.Path))
            Node(feed.Path, (feed.Error is not null ? "⚠ " : "") + feed.Name + (feed.Loading ? " …" : Unread(feed.Unread)));
        Tree.SelectedNode = nodes.GetValueOrDefault(path) ?? nodes[""];
        filling = false;
        FillArticles();
    }

    sealed record FeedLabel(string Path, string Text)
    {
        public override string ToString() => Text;
    }

    static string Unread(int n) => n > 0 ? $" ({n})" : "";

    IEnumerable<RssFeed> Chosen => Rss.Feeds.Where(f => path.Length == 0 || f.Path.Equals(path, StringComparison.OrdinalIgnoreCase) || f.Path.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase));

    void FillArticles()
    {
        filling = true;
        var selected = (Articles.SelectedItem as ListViewItem)?.Tag;
        Articles.Items.Clear();
        foreach (var article in Chosen.SelectMany(Rss.ArticlesOf).OrderByDescending(a => a.Date).Take(1000))
        {
            var title = new TextBlock { Text = article.Title, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = article.Read ? Microsoft.UI.Text.FontWeights.Normal : Microsoft.UI.Text.FontWeights.SemiBold };
            var item = new ListViewItem { Tag = article, Content = new StackPanel { Padding = new(0, 6, 0, 6), Children = { title, Ui.Dim(article.Date.LocalDateTime.ToString("g")) } } };
            Articles.Items.Add(item);
            if (ReferenceEquals(article, selected))
                Articles.SelectedItem = item;
        }
        var failed = Chosen.FirstOrDefault(f => f.Error is not null);
        Empty.Visibility = Articles.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = Rss.Feeds.Count == 0 ? "Add a feed to see its articles here. Download rules can then add new torrents for you." : failed?.Error ?? "No articles yet.";
        filling = false;
    }

    RssArticle? Current => (Articles.SelectedItem as ListViewItem)?.Tag as RssArticle;

    void OnFeed(TreeView sender, TreeViewSelectionChangedEventArgs e)
    {
        if (filling || sender.SelectedNode?.Content is not FeedLabel label)
            return;
        path = label.Path;
        FillArticles();
    }

    void OnArticle(object sender, SelectionChangedEventArgs e)
    {
        if (Current is not { } article)
            return;
        ArticleTitle.Text = article.Title;
        ArticleMeta.Text = string.Join("  ", ((string[])[article.Date.LocalDateTime.ToString("f"), article.Author]).Where(t => t.Length > 0));
        // Shown as plain text: a web view would load remote pictures outside the tunnel.
        ArticleText.Text = WebUtility.HtmlDecode(Tags().Replace(Breaks().Replace(article.Description, "\n"), "")).Trim();
        ArticleActions.Visibility = Visibility.Visible;
        if (!filling && !article.Read)
            Rss.MarkRead("", article.Id);
    }

    [GeneratedRegex(@"<(br|/p|/div|/li|/tr)\b[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex Breaks();
    [GeneratedRegex(@"<[^>]*>")] private static partial Regex Tags();

    void OnDownload(object sender, RoutedEventArgs e)
    {
        if (Current is { } article)
            _ = App.Window.TryAsync(() => Rss.DownloadAsync(article), "This article could not be added");
    }

    void OnOpen(object sender, RoutedEventArgs e)
    {
        if (Current is { } article)
            Interop.OpenWeb(article.Link);
    }

    async void OnTurnOn(object sender, RoutedEventArgs e)
    {
        var next = App.Host.Settings.Clone();
        next.RssEnabled = true;
        await App.Host.ApplySettingsAsync(next);
        Fill();
        _ = Rss.RefreshAllAsync();
    }

    string Below => Rss.Folders.Contains(path) ? path + "\\" : "";

    async void OnAddFeed(object sender, RoutedEventArgs e)
    {
        var url = new TextBox { Header = "Web address", PlaceholderText = "https://" };
        var name = new TextBox { Header = "Name", PlaceholderText = "Optional" };
        var dialog = new ContentDialog { Title = "Add a feed", PrimaryButtonText = "Add", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary, Content = new StackPanel { Spacing = 12, Width = 420, Children = { url, name } } };
        if (await App.Window.ShowAsync(dialog) == ContentDialogResult.Primary)
            await App.Window.TryAsync(() =>
            {
                var label = name.Text.Trim().Length > 0 ? name.Text.Trim() : Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out var uri) ? uri.Host : "";
                Rss.AddFeed(url.Text.Trim(), label.Length > 0 ? Below + label : "");
                return Task.CompletedTask;
            }, "The feed was not added");
    }

    async void OnAddFolder(object sender, RoutedEventArgs e)
    {
        if (await App.Window.AskAsync("New folder", "Name", "", "Add") is { } name)
            await App.Window.TryAsync(() => { Rss.AddFolder(Below + name); return Task.CompletedTask; }, "The folder was not added");
    }

    void OnRefresh(object sender, RoutedEventArgs e) => _ = Rss.RefreshAllAsync();

    void OnFeedMenu(UIElement sender, ContextRequestedEventArgs e)
    {
        var target = path;
        var menu = new MenuFlyout();
        void Add(string text, Func<Task> run)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) => _ = App.Window.TryAsync(run);
            menu.Items.Add(item);
        }
        Add("Refresh", () => Task.WhenAll(Chosen.Select(Rss.RefreshAsync)));
        Add("Mark all as read", () => { Rss.MarkRead(target); return Task.CompletedTask; });
        if (target.Length > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            Add("Rename or move…", async () =>
            {
                if (await App.Window.AskAsync("Rename or move", @"Name. Use a backslash for folders, such as Shows\News", target, "Save") is { } to)
                    Rss.Move(target, path = to);
            });
            if (Rss.Feeds.FirstOrDefault(f => f.Path == target) is { } feed)
            {
                Add("Change address…", async () => { if (await App.Window.AskAsync("Feed address", "Web address", feed.Url, "Save") is { } url) Rss.SetUrl(target, url); });
                Add("Copy address", () => { TorrentsPage.Copy(feed.Url); return Task.CompletedTask; });
            }
            Add("Remove", async () =>
            {
                if (await App.Window.ConfirmAsync("Remove this?", target, "Remove"))
                    Rss.Remove(target);
            });
        }
        menu.ShowAt((FrameworkElement)e.OriginalSource);
        e.Handled = true;
    }

    // ---- Rules ------------------------------------------------------------------------------------------------

    async void OnRules(object sender, RoutedEventArgs e)
    {
        while (true)
        {
            string? next = null;
            var list = new StackPanel { Spacing = 8, Width = 480 };
            var dialog = new ContentDialog { Title = "Download rules", CloseButtonText = "Done", PrimaryButtonText = "New rule", Content = new ScrollViewer { Content = list, MaxHeight = 480 } };
            if (!App.Host.Settings.RssAutoDownload)
            {
                var on = new Button { Content = "Turn on" };
                on.Click += async (_, _) => { var s = App.Host.Settings.Clone(); s.RssAutoDownload = true; await App.Host.ApplySettingsAsync(s); next = "again"; dialog.Hide(); };
                list.Children.Add(new InfoBar { IsOpen = true, IsClosable = false, Title = "Rules are switched off", Message = "Nothing is downloaded by itself until you turn them on.", ActionButton = on });
            }
            foreach (var rule in Rss.Rules)
            {
                var enabled = new CheckBox { IsChecked = rule.Enabled, Content = rule.Name };
                enabled.Click += (_, _) => { rule.Enabled = enabled.IsChecked == true; Rss.SetRule(rule); };
                var edit = new Button { Content = "Edit" };
                var remove = new Button { Content = "Remove" };
                edit.Click += (_, _) => { next = rule.Name; dialog.Hide(); };
                remove.Click += (_, _) => { Rss.RemoveRule(rule.Name); next = "again"; dialog.Hide(); };
                var row = new Grid { ColumnSpacing = 8, ColumnDefinitions = { new(), new() { Width = GridLength.Auto }, new() { Width = GridLength.Auto } } };
                Grid.SetColumn(edit, 1);
                Grid.SetColumn(remove, 2);
                foreach (var child in (UIElement[])[enabled, edit, remove])
                    row.Children.Add(child);
                list.Children.Add(row);
            }
            if (Rss.Rules.Count == 0)
                list.Children.Add(Ui.Dim("A rule looks at each new article and adds the torrents that match."));
            var answer = await App.Window.ShowAsync(dialog);
            if (answer == ContentDialogResult.Primary)
                await EditRuleAsync(null);
            else if (next is null)
                return;
            else if (next != "again")
                await EditRuleAsync(Rss.Rules.First(r => r.Name == next));
        }
    }

    static async Task EditRuleAsync(RssRule? existing)
    {
        var rule = existing ?? new RssRule();
        var name = new TextBox { Header = "Name", Text = rule.Name };
        var must = new TextBox { Header = "Must contain", Text = rule.MustContain, PlaceholderText = "Words that all have to match. Separate alternatives with |" };
        var not = new TextBox { Header = "Must not contain", Text = rule.MustNotContain };
        var regex = new CheckBox { Content = "These are regular expressions", IsChecked = rule.UseRegex };
        var episodes = new TextBox { Header = "Episodes", Text = rule.EpisodeFilter, PlaceholderText = "Season 1, episodes 2, 8 to 15 and 30 on: 1x2;8-15;30-" };
        var smart = new CheckBox { Content = "Skip episodes this rule has already downloaded", IsChecked = rule.SmartFilter };
        var days = Ui.Number("Days to wait after a match", rule.IgnoreDays);
        var category = Ui.Choice("Category", rule.Category, [("None", ""), .. App.Host.Session.Categories.Keys.Order().Select(c => (c, c))]);
        var tags = new TextBox { Header = "Tags, separated by commas", Text = string.Join(", ", rule.Tags) };
        var save = new TextBox { Header = "Save in", Text = rule.SavePath, PlaceholderText = "Same as in Settings" };
        var stopped = Ui.Choice("When added", rule.AddStopped is null ? 0 : rule.AddStopped.Value ? 2 : 1, ("Same as in Settings", 0), ("Start", 1), ("Leave stopped", 2));
        var feeds = Rss.Feeds.Select(f => new CheckBox { Content = f.Path, Tag = f.Url, IsChecked = rule.Feeds.Contains(f.Url) }).ToList();
        var preview = Ui.Dim("");
        RssRule Read() => new()
        {
            Name = name.Text.Trim(), Enabled = rule.Enabled, Priority = rule.Priority, MustContain = must.Text.Trim(), MustNotContain = not.Text.Trim(), UseRegex = regex.IsChecked == true, EpisodeFilter = episodes.Text.Trim(), SmartFilter = smart.IsChecked == true,
            IgnoreDays = (int)days.Or(), LastMatch = rule.LastMatch, SeenEpisodes = rule.SeenEpisodes, Category = category.Value<string>(), Tags = [.. tags.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)], SavePath = save.Text.Trim(),
            AddStopped = stopped.Value<int>() switch { 0 => null, 1 => false, _ => true }, Layout = rule.Layout, Feeds = [.. feeds.Where(f => f.IsChecked == true).Select(f => (string)f.Tag)],
        };
        void Preview()
        {
            var matches = Rss.Preview(Read()).SelectMany(f => f.Articles).Select(a => a.Title).ToList();
            preview.Text = matches.Count == 0 ? "No current article matches." : $"Matches now:\n{string.Join("\n", matches.Take(8))}{(matches.Count > 8 ? $"\nand {matches.Count - 8} more" : "")}";
        }
        foreach (var box in (TextBox[])[must, not, episodes])
            box.TextChanged += (_, _) => Preview();
        foreach (var box in (CheckBox[])[regex, .. feeds])
            box.Click += (_, _) => Preview();
        Preview();
        var panel = new StackPanel { Spacing = 12, Width = 460, Padding = new(0, 0, 14, 0) };
        foreach (var child in (UIElement[])[name, must, not, regex, episodes, smart, days, new TextBlock { Text = "Feeds to watch" }, .. feeds, category, tags, Ui.FolderBox(save), stopped, preview])
            panel.Children.Add(child);
        var dialog = new ContentDialog { Title = existing is null ? "New rule" : "Edit rule", PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary, Content = new ScrollViewer { Content = panel, MaxHeight = 540 } };
        if (await App.Window.ShowAsync(dialog) != ContentDialogResult.Primary)
            return;
        await App.Window.TryAsync(() =>
        {
            var next = Read();
            if (existing is not null && next.Name.Length > 0 && next.Name != existing.Name)
                Rss.RenameRule(existing.Name, next.Name);
            Rss.SetRule(next);
            return Task.CompletedTask;
        }, "The rule was not saved");
    }
}
