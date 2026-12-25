using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using WinUI.TableView;

namespace WinTorrent.App.Controls;

/// <summary>Shared setup for the smaller tables.</summary>
public static class Lists
{
    public static TableView Table<T>(ObservableCollection<T> items, params (string Header, string Path, string? Sort, double Width, bool Right)[] columns)
    {
        var table = new TableView
        {
            AutoGenerateColumns = false, IsReadOnly = true, SelectionUnit = TableViewSelectionUnit.Row, SelectionMode = ListViewSelectionMode.Extended, CanFilterColumns = false,
            CornerButtonMode = TableViewCornerButtonMode.None, HeadersVisibility = TableViewHeadersVisibility.Columns, GridLinesVisibility = TableViewGridLinesVisibility.None,
            HeaderGridLinesVisibility = TableViewGridLinesVisibility.None, RowHeight = 32, RowMinHeight = 32, HeaderRowHeight = 34,
        };
        foreach (var (header, path, sort, width, right) in columns)
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, right ? TextAlignment.Right : TextAlignment.Left));
            style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(12, 0, 12, 0)));
            table.Columns.Add(new TableViewTextColumn
            {
                Header = header, Binding = new Binding { Path = new PropertyPath(path), Mode = BindingMode.OneWay }, SortMemberPath = sort ?? path, Width = new GridLength(width), ElementStyle = style, CanFilter = false,
            });
        }
        table.ItemsSource = items;
        return table;
    }

    /// <summary>Opens a menu for a right-click, a long press or the menu key. The row under it is selected first, as Explorer does. Null means the empty space below the rows.</summary>
    public static void Menu(TableView table, Action<MenuFlyout, object?> fill)
    {
        table.AddHandler(UIElement.ContextRequestedEvent, new Windows.Foundation.TypedEventHandler<UIElement, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs>((_, e) =>
        {
            var element = e.OriginalSource as DependencyObject;
            while (element is not null and not TableViewRow and not TableViewHeaderRow && !ReferenceEquals(element, table))
                element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element);
            if (element is TableViewHeaderRow)
                return;
            var item = element is TableViewRow row ? table.ItemFromContainer(row) : null;
            if (item is not null && !table.SelectedItems.Contains(item))
                table.SelectedItem = item;
            var menu = new MenuFlyout();
            fill(menu, item);
            e.Handled = true;
            if (menu.Items.Count == 0)
                return;
            if (e.TryGetPosition(table, out var point))
                menu.ShowAt(table, point);
            else
                menu.ShowAt(element as FrameworkElement ?? table);
        }), true);
    }

    /// <summary>Replaces only rows that changed, matched by key, so that scrolling and selection stay put.</summary>
    public static void Sync<T>(ObservableCollection<T> current, IReadOnlyList<T> wanted, Func<T, object> key) where T : notnull
    {
        var keys = wanted.Select(key).ToHashSet();
        for (var i = current.Count - 1; i >= 0; i--)
            if (!keys.Contains(key(current[i])))
                current.RemoveAt(i);
        var places = new Dictionary<object, int>();
        for (var i = 0; i < current.Count; i++)
            places[key(current[i])] = i;
        foreach (var item in wanted)
        {
            if (!places.TryGetValue(key(item), out var at))
                current.Add(item);
            else if (!current[at].Equals(item))
                current[at] = item;
        }
    }
}
