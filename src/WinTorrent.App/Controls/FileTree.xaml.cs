using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinTorrent.Core.Session;

namespace WinTorrent.App.Controls;

/// <summary>A file, or a folder that sums up what is in it.</summary>
public sealed partial class FileNode(string name, string path, int depth) : INotifyPropertyChanged
{
    static readonly PropertyChangedEventArgs Everything = new(null);

    public string Name { get; } = name;
    public override string ToString() => Name;
    public string Path { get; } = path;
    public int Depth { get; } = depth;
    public int Index { get; init; } = -1;
    public bool IsFolder => Index < 0;
    public bool Open { get; set; } = true;
    public List<FileNode> Children { get; } = [];
    public long Size { get; set; }
    public double Done { get; set; }
    public double Availability { get; set; }
    /// <summary>Null when the files in a folder differ.</summary>
    public FilePriority? Priority { get; set; } = FilePriority.Normal;
    public event PropertyChangedEventHandler? PropertyChanged;

    public Thickness Indent => new(Depth * 20, 0, 0, 0);
    public string Glyph => IsFolder ? "\uE8B7" : "\uE8A5";
    public string Arrow => !IsFolder ? "" : Open ? "\uE70D" : "\uE76C";
    public string SizeText => Format.Size(Size);
    public double Percent => Size == 0 ? 100 : Done / Size * 100;
    public string PercentText => Format.Percent(Size == 0 ? 1 : Done / Size);
    public string RemainingText => Priority == FilePriority.Skip ? "" : Format.Size((long)(Size - Done));
    public string AvailabilityText => Availability > 0 ? Availability.ToString("0.00") : "";
    public string PriorityText => Priority is null ? "Mixed" : Priority switch { FilePriority.Skip => "Skip", FilePriority.Low => "Low", FilePriority.High => "High", FilePriority.Maximum => "Highest", _ => "Normal" };
    public bool? Wanted => Priority is not null ? Priority != FilePriority.Skip : null;

    public void Changed() => PropertyChanged?.Invoke(this, Everything);
    public IEnumerable<FileNode> Files => IsFolder ? Children.SelectMany(c => c.Files) : [this];

    public void SumUp()
    {
        if (!IsFolder)
            return;
        Children.ForEach(c => c.SumUp());
        Size = Children.Sum(c => c.Size);
        Done = Children.Sum(c => c.Done);
        Availability = Size == 0 ? 0 : Children.Sum(c => c.Availability * c.Size) / Size;
        var priorities = Children.Select(c => c.Priority).Distinct().ToList();
        Priority = priorities.Count == 1 ? priorities[0] : null;
    }

    public static List<FileNode> Build(IReadOnlyList<FileRow> files)
    {
        var root = new FileNode("", "", -1);
        var folders = new Dictionary<string, FileNode>(StringComparer.OrdinalIgnoreCase) { [""] = root };
        FileNode Folder(string path)
        {
            if (folders.TryGetValue(path, out var found))
                return found;
            var cut = path.LastIndexOf('\\');
            var parent = Folder(cut < 0 ? "" : path[..cut]);
            var made = folders[path] = new FileNode(path[(cut + 1)..], path, parent.Depth + 1);
            parent.Children.Add(made);
            return made;
        }
        foreach (var file in files)
        {
            var path = file.Path.Replace('/', '\\');
            var cut = path.LastIndexOf('\\');
            var parent = Folder(cut < 0 ? "" : path[..cut]);
            parent.Children.Add(new FileNode(path[(cut + 1)..], path, parent.Depth + 1) { Index = file.Index, Size = file.Size, Done = file.Progress * file.Size, Priority = file.Priority, Availability = file.Availability });
        }
        void Sort(FileNode node)
        {
            node.Children.Sort((a, b) => a.IsFolder != b.IsFolder ? a.IsFolder ? -1 : 1 : StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
            node.Children.ForEach(Sort);
        }
        Sort(root);
        root.SumUp();
        return root.Children;
    }
}

/// <summary>The content of a torrent with a choice for every file. Works on a torrent in the list or on one that is being added.</summary>
public sealed partial class FileTree : UserControl
{
    readonly ObservableCollection<FileNode> shown = [];
    List<FileNode> roots = [];
    string? id;
    string filter = "";
    int count = -1;

    /// <summary>Set while adding: choices are kept here instead of being applied.</summary>
    public Dictionary<int, FilePriority>? Choices { get; private set; }
    public event Action? ChoicesChanged;

    public FileTree()
    {
        InitializeComponent();
        Items.ItemsSource = shown;
    }

    public void Show(string? torrent)
    {
        (id, count, roots) = (torrent, -1, []);
        shown.Clear();
    }

    public void ShowNew(IReadOnlyList<FileRow> files)
    {
        Choices = [];
        ProgressHead.Visibility = LeftHead.Visibility = Visibility.Collapsed;
        roots = FileNode.Build(files);
        Fill();
    }

    public long SelectedSize => roots.SelectMany(r => r.Files).Where(f => f.Priority != FilePriority.Skip).Sum(f => f.Size);

    public async Task RefreshAsync()
    {
        if (id is not { } torrent)
            return;
        var files = await App.Host.Session.GetFilesAsync(torrent);
        if (id != torrent)
            return;
        if (files.Count != count || !roots.SelectMany(r => r.Files).Select(f => (f.Index, f.Path)).ToHashSet().SetEquals(files.Select(f => (f.Index, f.Path.Replace('/', '\\')))))
        {
            count = files.Count;
            roots = FileNode.Build(files);
            Fill();
            return;
        }
        var byIndex = files.ToDictionary(f => f.Index);
        foreach (var node in roots.SelectMany(r => r.Files))
        {
            var file = byIndex[node.Index];
            (node.Done, node.Priority, node.Availability) = (file.Progress * file.Size, file.Priority, file.Availability);
        }
        Announce();
    }

    void Announce()
    {
        roots.ForEach(r => r.SumUp());
        foreach (var node in shown)
            node.Changed();
    }

    void Fill()
    {
        shown.Clear();
        bool Matches(FileNode n) => filter.Length == 0 || n.Files.Any(f => f.Path.Contains(filter, StringComparison.CurrentCultureIgnoreCase));
        void Visit(FileNode node)
        {
            if (!Matches(node))
                return;
            shown.Add(node);
            if (node.Open || filter.Length > 0)
                node.Children.ForEach(Visit);
        }
        roots.ForEach(Visit);
    }

    void OnFilter(object sender, TextChangedEventArgs e)
    {
        filter = ((TextBox)sender).Text.Trim();
        Fill();
    }

    void OnArrow(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is FileNode { IsFolder: true } node)
        {
            node.Open = !node.Open;
            Fill();
        }
    }

    void OnCheck(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is FileNode node)
            Set([node], node.Priority == FilePriority.Skip || node.Priority is null ? FilePriority.Normal : FilePriority.Skip);
    }

    void OnAll(object sender, RoutedEventArgs e) => Set(filter.Length == 0 ? roots : shown.Where(n => !n.IsFolder), FilePriority.Normal);
    void OnNone(object sender, RoutedEventArgs e) => Set(filter.Length == 0 ? roots : shown.Where(n => !n.IsFolder), FilePriority.Skip);

    void Set(IEnumerable<FileNode> nodes, FilePriority priority)
    {
        var files = nodes.SelectMany(n => n.Files).Distinct().ToList();
        files.ForEach(f => f.Priority = priority);
        Announce();
        if (Choices is not null)
        {
            files.ForEach(f => Choices[f.Index] = priority);
            ChoicesChanged?.Invoke();
        }
        else if (id is { } torrent)
        {
            _ = App.Window.TryAsync(() => App.Host.Session.SetPrioritiesAsync(torrent, files.Select(f => f.Index), priority));
        }
    }

    void OnMenu(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not FileNode node)
            return;
        if (!Items.SelectedItems.Contains(node))
            Items.SelectedItem = node;
        var chosen = Items.SelectedItems.OfType<FileNode>().ToList();
        var menu = new MenuFlyout();
        void Add(string text, Action run)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        if (id is { } torrent && chosen.Count == 1 && App.Host.Session.Find(torrent) is { } t)
        {
            var root = Directory.Exists(t.ContentPath) ? t.ContentPath : Path.GetDirectoryName(t.ContentPath) ?? t.SavePath;
            string FullPath() => Path.Combine(root, node.Path);
            Add("Open", () => Interop.OpenContent(FullPath()));
            Add("Show in folder", () => Interop.Reveal(FullPath()));
            Add("Rename…", async () =>
            {
                if (await App.Window.AskAsync("Rename", "New name", node.Name, "Rename") is not { } name)
                    return;
                var target = Path.Combine(Path.GetDirectoryName(node.Path) ?? "", name);
                await App.Window.TryAsync(() => node.IsFolder ? App.Host.Session.RenameFolderAsync(torrent, node.Path, target) : App.Host.Session.RenameFileAsync(torrent, node.Index, target));
            });
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        foreach (var (text, priority) in ((string, FilePriority)[])[("Do not download", FilePriority.Skip), ("Low priority", FilePriority.Low), ("Normal priority", FilePriority.Normal), ("High priority", FilePriority.High), ("Highest priority", FilePriority.Maximum)])
            Add(text, () => Set(chosen, priority));
        menu.ShowAt((FrameworkElement)e.OriginalSource);
        e.Handled = true;
    }
}
