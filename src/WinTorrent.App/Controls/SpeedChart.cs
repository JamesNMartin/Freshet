using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace WinTorrent.App.Controls;

/// <summary>One sample a second for the whole session, kept for an hour whether or not the chart is open.</summary>
public static class SpeedHistory
{
    public const int Capacity = 3600;
    static readonly List<(DateTime Time, long Down, long Up)> Items = [];

    public static void Add(long down, long up)
    {
        if (Items.Count >= Capacity)
            Items.RemoveAt(0);
        Items.Add((DateTime.Now, down, up));
    }

    public static IReadOnlyList<(DateTime Time, long Down, long Up)> Last(int seconds) => Items.Count <= seconds ? [.. Items] : Items.GetRange(Items.Count - seconds, seconds);
}

/// <summary>Download and upload speed on one shared axis, with a crosshair that reads out both.</summary>
public sealed partial class SpeedChart : Grid
{
    const double Left = 78, Bottom = 22, Top = 8, Right = 12;
    readonly Canvas canvas = new() { Background = new SolidColorBrush(Colors.Transparent) };
    readonly TextBlock readDown = new(), readUp = new(), readTime = new();
    readonly Rectangle swatchDown = new() { Width = 14, Height = 3, RadiusX = 1.5, RadiusY = 1.5, VerticalAlignment = VerticalAlignment.Center };
    readonly Rectangle swatchUp = new() { Width = 14, Height = 3, RadiusX = 1.5, RadiusY = 1.5, VerticalAlignment = VerticalAlignment.Center };
    double? pointer;

    public int Seconds { get; private set; } = 300;

    public SpeedChart()
    {
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new());
        var range = new ComboBox { ItemsSource = new[] { "1 minute", "5 minutes", "30 minutes", "1 hour" }, SelectedIndex = 1, MinWidth = 120 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(range, "Time range");
        range.SelectionChanged += (_, _) => { Seconds = ((int[])[60, 300, 1800, 3600])[range.SelectedIndex]; Draw(); };
        readTime.Style = (Style)Application.Current.Resources["Muted"];
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new(0, 0, 0, 8) };
        foreach (var child in (UIElement[])[range, new Border { Width = 8 }, swatchDown, readDown, new Border { Width = 8 }, swatchUp, readUp, new Border { Width = 8 }, readTime])
            head.Children.Add(child);
        foreach (var text in (TextBlock[])[readDown, readUp, readTime])
            text.VerticalAlignment = VerticalAlignment.Center;
        Children.Add(head);
        SetRow(canvas, 1);
        Children.Add(canvas);
        canvas.SizeChanged += (_, _) => Draw();
        canvas.PointerMoved += (_, e) => { pointer = e.GetCurrentPoint(canvas).Position.X; Draw(); };
        canvas.PointerExited += (_, _) => { pointer = null; Draw(); };
        ActualThemeChanged += (_, _) => Draw();
    }

    /// <summary>1, 2 or 5 times a power of two units, so the axis reads "2 MiB/s" and not "1.86 MiB/s".</summary>
    static double NiceStep(double maximum)
    {
        var raw = Math.Max(maximum, 4096) / 4;
        double unit = 1;
        while (raw / unit >= 1024)
            unit *= 1024;
        foreach (var step in (double[])[1, 2, 5, 10, 20, 50, 100, 200, 500, 1024])
            if (raw / unit <= step)
                return step * unit;
        return 1024 * unit;
    }

    public void Draw()
    {
        double width = canvas.ActualWidth, height = canvas.ActualHeight;
        canvas.Children.Clear();
        if (width < 160 || height < 60)
            return;
        var dark = ActualTheme == ElementTheme.Dark;
        var down = new SolidColorBrush(dark ? Color.FromArgb(255, 0x33, 0x8c, 0xed) : Color.FromArgb(255, 0x25, 0x7d, 0xe0));
        var up = new SolidColorBrush(dark ? Color.FromArgb(255, 0xe7, 0x66, 0x24) : Color.FromArgb(255, 0xf4, 0x72, 0x30));
        (swatchDown.Fill, swatchUp.Fill) = (down, up);
        var grid = App.Brush("DividerStrokeColorDefaultBrush");
        var ink = App.Brush("TextFillColorSecondaryBrush");
        var data = SpeedHistory.Last(Seconds);
        var step = NiceStep(data.Count == 0 ? 0 : data.Max(d => Math.Max(d.Down, d.Up)));
        double plotWidth = width - Left - Right, plotHeight = height - Top - Bottom, top = step * 4;
        double X(int index) => Left + plotWidth * (Seconds - data.Count + index) / Math.Max(1, Seconds - 1);
        double Y(double value) => Top + plotHeight * (1 - value / top);

        for (var i = 0; i <= 4; i++)
        {
            var y = Math.Round(Y(step * i));
            canvas.Children.Add(new Line { X1 = Left, X2 = width - Right, Y1 = y, Y2 = y, Stroke = grid, StrokeThickness = 1 });
            var label = new TextBlock { Text = i == 0 ? "0" : AxisLabel(step * i), FontSize = 12, Foreground = ink, Width = Left - 10, TextAlignment = TextAlignment.Right };
            Canvas.SetTop(label, y - 9);
            canvas.Children.Add(label);
        }
        foreach (var (fraction, align) in ((double, TextAlignment)[])[(0, TextAlignment.Left), (0.5, TextAlignment.Center), (1, TextAlignment.Right)])
        {
            var ago = TimeSpan.FromSeconds(Seconds * (1 - fraction));
            var label = new TextBlock { Text = fraction == 1 ? "now" : $"{Format.Time(ago).Replace(" 0s", "").Replace(" 0m", "")} ago", FontSize = 12, Foreground = ink, Width = 100, TextAlignment = align };
            Canvas.SetLeft(label, Left + (plotWidth - 100) * fraction);
            Canvas.SetTop(label, height - Bottom + 4);
            canvas.Children.Add(label);
        }
        if (data.Count > 1)
        {
            // More points than pixels only costs time; take the highest in each group so that peaks survive.
            var stride = Math.Max(1, (int)(data.Count / plotWidth));
            Polyline Trace(Func<int, long> value, Brush brush)
            {
                var points = new PointCollection();
                for (var i = 0; i < data.Count; i += stride)
                    points.Add(new Point(X(i), Y(Enumerable.Range(i, Math.Min(stride, data.Count - i)).Max(value))));
                return new Polyline { Points = points, Stroke = brush, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
            }
            canvas.Children.Add(Trace(i => data[i].Up, up));
            canvas.Children.Add(Trace(i => data[i].Down, down));
        }
        var at = data.Count - 1;
        if (pointer is { } p && data.Count > 0 && p >= Left && p <= width - Right)
        {
            at = Math.Clamp((int)Math.Round((p - Left) / plotWidth * (Seconds - 1)) - (Seconds - data.Count), 0, data.Count - 1);
            canvas.Children.Add(new Line { X1 = X(at), X2 = X(at), Y1 = Top, Y2 = Top + plotHeight, Stroke = ink, StrokeThickness = 1 });
            foreach (var (value, brush) in ((long, Brush)[])[(data[at].Up, up), (data[at].Down, down)])
            {
                var dot = new Ellipse { Width = 10, Height = 10, Fill = brush, Stroke = App.Brush("SolidBackgroundFillColorBaseBrush"), StrokeThickness = 2 };
                Canvas.SetLeft(dot, X(at) - 5);
                Canvas.SetTop(dot, Y(value) - 5);
                canvas.Children.Add(dot);
            }
        }
        readDown.Text = "Download " + Format.Speed(at < 0 ? 0 : data[at].Down, false);
        readUp.Text = "Upload " + Format.Speed(at < 0 ? 0 : data[at].Up, false);
        readTime.Text = pointer is null || at < 0 ? "" : data[at].Time.ToString("T");
    }

    static string AxisLabel(double bytes)
    {
        var unit = 0;
        while (bytes >= 1024 && unit < 4)
        {
            bytes /= 1024;
            unit++;
        }
        return $"{bytes:0.##} {((string[])["B", "KiB", "MiB", "GiB", "TiB"])[unit]}/s";
    }
}
