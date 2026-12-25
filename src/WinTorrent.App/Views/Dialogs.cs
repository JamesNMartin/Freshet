using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MonoTorrent;
using WinTorrent.App.Controls;
using WinTorrent.Core;
using WinTorrent.Core.Services;
using WinTorrent.Core.Session;

namespace WinTorrent.App.Views;

/// <summary>Small building blocks, so that the dialogs read as a list of what they ask.</summary>
static class Ui
{
    public static TextBlock Dim(string text) => new() { Text = text, Style = (Style)Application.Current.Resources["Dim"], TextWrapping = TextWrapping.Wrap };

    public static Grid WithButton(FrameworkElement main, string text, Func<Task> run)
    {
        var button = new Button { Content = text, VerticalAlignment = VerticalAlignment.Bottom };
        button.Click += async (_, _) => await run();
        var grid = new Grid { ColumnSpacing = 8, ColumnDefinitions = { new(), new() { Width = GridLength.Auto } } };
        Grid.SetColumn(button, 1);
        grid.Children.Add(main);
        grid.Children.Add(button);
        return grid;
    }

    public static Grid FolderBox(TextBox box) => WithButton(box, "Browse", async () =>
    {
        if (await Interop.PickFolderAsync(App.Window) is { } folder)
            box.Text = folder;
    });

    public static ComboBox Choice<T>(string header, T selected, params (string Text, T Value)[] options)
    {
        var box = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (text, value) in options)
        {
            box.Items.Add(new ComboBoxItem { Content = text, Tag = value });
            if (Equals(value, selected))
                box.SelectedIndex = box.Items.Count - 1;
        }
        if (box.SelectedIndex < 0)
            box.SelectedIndex = 0;
        return box;
    }

    public static T Value<T>(this ComboBox box) => (T)((ComboBoxItem)box.SelectedItem).Tag;

    public static NumberBox Number(string header, double value, double minimum = 0, double maximum = 1_000_000_000) => new()
    {
        Header = header, Value = value, Minimum = minimum, Maximum = maximum, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, HorizontalAlignment = HorizontalAlignment.Stretch,
    };

    public static double Or(this NumberBox box, double fallback = 0) => double.IsNaN(box.Value) ? fallback : box.Value;
}

public sealed partial class AddDialog : ContentDialog
{
    readonly string? magnet;
    readonly byte[]? content;
    readonly string source;
    readonly TextBox save = new() { Header = "Save in" }, tags = new() { Header = "Tags, separated by commas" }, name;
    readonly ComboBox category = new() { Header = "Category", HorizontalAlignment = HorizontalAlignment.Stretch }, layout, stopAt;
    readonly CheckBox start = new() { Content = "Start right away" }, top = new() { Content = "Put at the top of the queue" }, skip = new() { Content = "Trust existing files without checking" },
        order = new() { Content = "Download in order" }, edges = new() { Content = "First and last pieces first" }, again = new() { Content = "Show this for every new torrent", IsChecked = true };
    readonly FileTree? files;
    readonly TextBlock size = new();
    bool pathChosen;

    /// <summary>Reads the source first, so that problems show up before the dialog does.</summary>
    public static async Task<AddDialog?> CreateAsync(string source)
    {
        if (source.Length is 40 or 32 && source.All(char.IsAsciiLetterOrDigit))
            source = "magnet:?xt=urn:btih:" + source;
        var (magnet, content) = await App.Host.Session.ResolveSourceAsync(source, allowLocal: true);
        return new AddDialog(source, magnet, content);
    }

    AddDialog(string source, string? magnet, byte[]? content)
    {
        (this.source, this.magnet, this.content) = (source, magnet, content);
        var s = App.Host.Settings;
        var torrent = content is null ? null : Torrent.Load(content.AsSpan());
        var link = magnet is null ? null : MagnetLink.TryParse(magnet, out var parsed) ? parsed : throw new FormatException("That is not a valid magnet link.");
        Title = "Add torrent";
        (PrimaryButtonText, CloseButtonText, DefaultButton) = ("Add", "Cancel", ContentDialogButton.Primary);
        Resources["ContentDialogMaxWidth"] = 1000.0;
        name = new TextBox { Header = "Name", Text = torrent?.Name ?? link?.Name ?? "" };
        save.Text = s.SavePath;
        save.TextChanged += (_, _) => pathChosen |= save.FocusState != FocusState.Unfocused;
        category.Items.Add("None");
        foreach (var c in App.Host.Session.Categories.Keys.Order())
            category.Items.Add(c);
        category.SelectedIndex = 0;
        category.SelectionChanged += (_, _) =>
        {
            if (pathChosen)
                return;
            var chosen = category.SelectedIndex > 0 ? App.Host.Session.Categories.GetValueOrDefault((string)category.SelectedItem) : null;
            save.Text = chosen is null ? s.SavePath : chosen.SavePath.Length > 0 ? chosen.SavePath : Path.Combine(s.SavePath, (string)category.SelectedItem);
        };
        layout = Ui.Choice("Folder", s.Layout, ("As in the torrent", ContentLayout.Original), ("Always make a folder", ContentLayout.Subfolder), ("No folder", ContentLayout.NoSubfolder));
        stopAt = Ui.Choice("Stop after", s.AddStopCondition, ("Do not stop", StopCondition.None), ("Details are received", StopCondition.MetadataReceived), ("Files are checked", StopCondition.FilesChecked));
        (start.IsChecked, top.IsChecked) = (!s.AddStopped, s.AddToTopOfQueue);

        var left = new StackPanel { Spacing = 12, Width = 330 };
        var folder = Ui.WithButton(save, "Browse", async () =>
        {
            if (await Interop.PickFolderAsync(App.Window) is { } picked)
                (save.Text, pathChosen) = (picked, true);
        });
        foreach (var child in (UIElement[])[name, folder, category, tags, layout, stopAt, start, top, skip, order, edges, again])
            left.Children.Add(child);
        var body = new Grid { ColumnSpacing = 24, ColumnDefinitions = { new() { Width = GridLength.Auto }, new() } };
        body.Children.Add(new ScrollViewer { Content = left, MaxHeight = 520, Padding = new(0, 0, 14, 0) });
        FrameworkElement right;
        if (torrent is not null)
        {
            files = new FileTree { Height = 400, Width = 520 };
            files.ShowNew([.. torrent.Files.Select((f, i) => new FileRow(i, f.Path, f.Length, 0, FilePriority.Normal, 0))]);
            files.ChoicesChanged += () => ShowSize(torrent.Size);
            ShowSize(torrent.Size);
            var details = Ui.Dim(string.Join("\n", ((string[])[torrent.InfoHashes.V1OrV2.ToHex().ToLowerInvariant(), torrent.CreationDate > DateTime.UnixEpoch ? "Created " + torrent.CreationDate.ToLocalTime().ToString("g") : "", torrent.Comment ?? ""]).Where(l => l.Length > 0)));
            right = new StackPanel { Spacing = 8, Children = { size, files, details } };
        }
        else
        {
            right = new StackPanel { Width = 380, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = "The file list is not in the link", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold }, Ui.Dim("It comes from other peers once the torrent starts. To choose files before anything downloads, set “Stop after” to “Details are received”.") } };
        }
        Grid.SetColumn(right, 1);
        body.Children.Add(right);
        Content = body;
        PrimaryButtonClick += OnAdd;
    }

    void ShowSize(long total)
    {
        var free = "";
        try
        {
            free = $", {Format.Size(new DriveInfo(Path.GetPathRoot(Path.GetFullPath(save.Text))!).AvailableFreeSpace)} free on the drive";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
        }
        size.Text = $"{Format.Size(files!.SelectedSize)} of {Format.Size(total)} selected{free}";
    }

    async void OnAdd(ContentDialog sender, ContentDialogButtonClickEventArgs e)
    {
        var wait = e.GetDeferral();
        try
        {
            if (!Path.IsPathFullyQualified(save.Text))
                throw new ArgumentException("Choose a full path for the save folder.");
            var chosen = category.SelectedIndex > 0 ? (string)category.SelectedItem : "";
            var options = new AddOptions
            {
                SavePath = pathChosen ? save.Text : null, Category = chosen, Tags = [.. tags.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)], Stopped = start.IsChecked != true, TopOfQueue = top.IsChecked == true,
                SkipCheck = skip.IsChecked == true, Sequential = order.IsChecked == true, EdgesFirst = edges.IsChecked == true, Layout = layout.Value<ContentLayout>(), StopCondition = stopAt.Value<StopCondition>(), Name = name.Text.Trim(), Priorities = files?.Choices,
            };
            var session = App.Host.Session;
            await Task.Run(() => magnet is not null ? session.AddMagnetAsync(magnet, options) : session.AddFileAsync(content!, options));
            if (App.Host.Settings.DeleteTorrentFileAfterAdd && content is not null && File.Exists(source))
                File.Delete(source);
            if (again.IsChecked != true)
            {
                var next = App.Host.Settings.Clone();
                next.ShowAddDialog = false;
                await App.Host.ApplySettingsAsync(next);
            }
        }
        catch (Exception ex)
        {
            e.Cancel = true;
            Title = new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap, FontSize = 14, Style = (Style)Application.Current.Resources["Bad"] };
        }
        finally
        {
            wait.Complete();
        }
    }
}

public sealed partial class LimitsDialog : ContentDialog
{
    public LimitsDialog(IReadOnlyList<TorrentSnapshot> torrents)
    {
        var first = torrents[0];
        Title = torrents.Count == 1 ? "Limits" : $"Limits for {torrents.Count} torrents";
        (PrimaryButtonText, CloseButtonText, DefaultButton) = ("Save", "Cancel", ContentDialogButton.Primary);
        var down = Ui.Number("Download limit in KiB/s (0 for none)", first.DownloadLimit);
        var up = Ui.Number("Upload limit in KiB/s (0 for none)", first.UploadLimit);
        // null follows the settings, negative means unlimited
        (ComboBox Mode, NumberBox Box, StackPanel Row) Share(string title, double? value, string unit)
        {
            var mode = Ui.Choice(title, value is null ? 0 : value < 0 ? 1 : 2, ("Same as in Settings", 0), ("No limit", 1), ("Custom", 2));
            var box = Ui.Number(unit, Math.Max(0, value ?? 0));
            box.Visibility = mode.Value<int>() == 2 ? Visibility.Visible : Visibility.Collapsed;
            mode.SelectionChanged += (_, _) => box.Visibility = mode.Value<int>() == 2 ? Visibility.Visible : Visibility.Collapsed;
            return (mode, box, new StackPanel { Spacing = 6, Children = { mode, box } });
        }
        var ratio = Share("Stop seeding at a ratio", first.RatioLimit, "Ratio");
        var time = Share("Stop after seeding for", first.SeedingMinutesLimit, "Minutes");
        var idle = Share("Stop after seeding idle for", first.InactiveMinutesLimit, "Minutes");
        var action = Ui.Choice<int>("When a limit is reached", first.ShareAction is { } a ? (int)a : -1, ("Same as in Settings", -1), ("Stop", (int)ShareLimitAction.Stop), ("Remove", (int)ShareLimitAction.Remove),
            ("Remove with its files", (int)ShareLimitAction.RemoveWithContent), ("Super seeding", (int)ShareLimitAction.SuperSeed));
        Content = new ScrollViewer { Content = new StackPanel { Spacing = 14, Width = 380, Padding = new(0, 0, 14, 0), Children = { down, up, ratio.Row, time.Row, idle.Row, action } } };
        PrimaryButtonClick += (_, _) => _ = App.Window.TryAsync(async () =>
        {
            static double? Read((ComboBox Mode, NumberBox Box, StackPanel) share) => share.Mode.Value<int>() switch { 0 => null, 1 => -1, _ => share.Box.Or() };
            foreach (var t in torrents)
            {
                await App.Host.Session.SetLimitsAsync(t.Id, (int)down.Or(), (int)up.Or());
                await App.Host.Session.SetShareLimitsAsync(t.Id, Read(ratio), (int?)Read(time), (int?)Read(idle), action.Value<int>() < 0 ? null : (ShareLimitAction)action.Value<int>());
            }
        });
    }
}

static class CategoryDialog
{
    /// <summary>Creates a category, or edits one. Returns its name.</summary>
    public static async Task<string?> EditAsync(string? existing)
    {
        var info = existing is null ? new CategoryInfo() : App.Host.Session.Categories.GetValueOrDefault(existing) ?? new CategoryInfo();
        var name = new TextBox { Header = "Name", Text = existing ?? "", IsEnabled = existing is null };
        var save = new TextBox { Header = "Save in", Text = info.SavePath, PlaceholderText = "A folder with the category's name" };
        var incomplete = new TextBox { Header = "Keep unfinished downloads in", Text = info.IncompletePath, PlaceholderText = "Same as in Settings" };
        var dialog = new ContentDialog
        {
            Title = existing is null ? "New category" : "Edit category", PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel { Spacing = 12, Width = 420, Children = { name, Ui.FolderBox(save), Ui.FolderBox(incomplete) } },
        };
        if (await App.Window.ShowAsync(dialog) != ContentDialogResult.Primary || name.Text.Trim().Length == 0)
            return null;
        try
        {
            App.Host.Session.SetCategory(name.Text.Trim(), new CategoryInfo { SavePath = save.Text.Trim(), IncompletePath = incomplete.Text.Trim() });
            return name.Text.Trim();
        }
        catch (ArgumentException ex)
        {
            await App.Window.TellAsync("The category was not saved", ex.Message);
            return null;
        }
    }
}

public sealed partial class CreateDialog : ContentDialog
{
    readonly CancellationTokenSource stop = new();

    public CreateDialog()
    {
        Title = "Create a torrent";
        (PrimaryButtonText, CloseButtonText, DefaultButton) = ("Create", "Cancel", ContentDialogButton.Primary);
        var source = new TextBox { Header = "File or folder to share" };
        var pickFile = new Button { Content = "Choose file" };
        var pickFolder = new Button { Content = "Choose folder" };
        pickFile.Click += async (_, _) => source.Text = await Interop.PickFileAsync(App.Window, "*") ?? source.Text;
        pickFolder.Click += async (_, _) => source.Text = await Interop.PickFolderAsync(App.Window) ?? source.Text;
        var format = Ui.Choice("Format", TorrentType.V1V2Hybrid, ("Hybrid, works everywhere", TorrentType.V1V2Hybrid), ("Version 1 only", TorrentType.V1Only), ("Version 2 only", TorrentType.V2Only));
        var piece = Ui.Choice("Piece size", 0, [("Automatic", 0), .. Enumerable.Range(14, 11).Select(p => (Format.Size(1L << p), 1 << p))]);
        var isPrivate = new CheckBox { Content = "Private: only use the trackers below" };
        var seed = new CheckBox { Content = "Start seeding when it is ready", IsChecked = true };
        TextBox Lines(string header) => new() { Header = header, AcceptsReturn = true, Height = 96, TextWrapping = TextWrapping.NoWrap };
        var trackers = Lines("Trackers, one per line. Leave an empty line between groups.");
        var web = Lines("Web servers with the same files, one per line");
        var comment = new TextBox { Header = "Comment" };
        var tag = new TextBox { Header = "Source" };
        var progress = new ProgressBar { Maximum = 1, Visibility = Visibility.Collapsed };
        var error = new TextBlock { Style = (Style)Application.Current.Resources["Bad"], Visibility = Visibility.Collapsed };
        var panel = new StackPanel { Spacing = 12, Width = 460, Padding = new(0, 0, 14, 0) };
        foreach (var child in (UIElement[])[source, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { pickFile, pickFolder } }, format, piece, trackers, web, comment, tag, isPrivate, seed, progress, error])
            panel.Children.Add(child);
        Content = new ScrollViewer { Content = panel };
        CloseButtonClick += (_, _) => stop.Cancel();
        PrimaryButtonClick += async (_, e) =>
        {
            var wait = e.GetDeferral();
            (IsPrimaryButtonEnabled, progress.Visibility, error.Visibility) = (false, Visibility.Visible, Visibility.Collapsed);
            try
            {
                var options = new CreateOptions
                {
                    Source = source.Text.Trim(), Format = format.Value<TorrentType>(), PieceSize = piece.Value<int>(), Private = isPrivate.IsChecked == true, Trackers = trackers.Text, WebSeeds = web.Text, Comment = comment.Text, SourceTag = tag.Text.Trim(),
                };
                var report = new Progress<double>(v => progress.Value = v);
                var bytes = await Task.Run(() => Creator.CreateAsync(options, report, stop.Token));
                if (await Interop.PickSaveAsync(App.Window, Path.GetFileName(options.Source.TrimEnd('\\')), "Torrent file", ".torrent") is not { } target)
                {
                    e.Cancel = true;
                    return;
                }
                await File.WriteAllBytesAsync(target, bytes);
                if (seed.IsChecked == true)
                    await App.Host.Session.AddFileAsync(bytes, new AddOptions { SavePath = Path.GetDirectoryName(options.Source.TrimEnd('\\')), Layout = ContentLayout.Original, AutoManaged = false, Stopped = false });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                e.Cancel = true;
                (error.Text, error.Visibility) = (ex.Message, Visibility.Visible);
            }
            finally
            {
                (IsPrimaryButtonEnabled, progress.Visibility) = (true, Visibility.Collapsed);
                wait.Complete();
            }
        };
    }
}
