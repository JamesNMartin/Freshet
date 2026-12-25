using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinTorrent.App.Controls;
using WinTorrent.Core;

namespace WinTorrent.App.Views;

public sealed record LogLine(LogEntry E)
{
    public string Time => E.Time.LocalDateTime.ToString("G");
    public int Id => E.Id;
    public string Level => E.Level switch { LogLevel.Info => "Information", LogLevel.Warning => "Warning", _ => "Error" };
    public string Message => E.Message;
}

public sealed partial class LogPage : Page
{
    readonly ObservableCollection<LogLine> lines = [];

    public LogPage()
    {
        InitializeComponent();
        Holder.Children.Add(Lists.Table(lines, ("Time", "Time", "Id", 180, false), ("Type", "Level", null, 110, false), ("Message", "Message", null, 900, false)));
        Fill();
        Log.Added += entry => DispatcherQueue.TryEnqueue(() =>
        {
            if (Wanted(entry))
                lines.Insert(0, new LogLine(entry));
            if (lines.Count > 5000)
                lines.RemoveAt(lines.Count - 1);
        });
    }

    bool Wanted(LogEntry entry) => Problems.IsChecked != true || entry.Level != LogLevel.Info;

    void Fill()
    {
        lines.Clear();
        foreach (var entry in Log.Entries.Reverse().Where(Wanted))
            lines.Add(new LogLine(entry));
    }

    void OnFilter(object sender, RoutedEventArgs e) => Fill();
    void OnCopy(object sender, RoutedEventArgs e) => TorrentsPage.Copy(string.Join(Environment.NewLine, lines.Reverse().Select(l => $"{l.Time}\t{l.Level}\t{l.Message}")));
    void OnOpen(object sender, RoutedEventArgs e) => Interop.Reveal(Log.FilePath!);
}
