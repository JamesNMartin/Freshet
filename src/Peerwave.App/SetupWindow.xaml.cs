using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;
using Peerwave.Core;
using Peerwave.Core.Services;
using Peerwave.Network.Vpn;

namespace Peerwave.App;

/// <summary>Installs, updates or removes the app. The setup program unpacks everything and starts this.</summary>
public sealed partial class SetupWindow : Window
{
    readonly Installation installation = new();
    readonly bool removing;
    string? installed;
    bool working;

    static string Version => typeof(AppHost).Assembly.GetName().Version!.ToString(3);

    public SetupWindow(bool removing)
    {
        this.removing = removing;
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(Bar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Peerwave.ico"));
        var scale = Interop.Scale(WinRT.Interop.WindowNative.GetWindowHandle(this));
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var (width, height) = (Math.Min(area.Width, (int)(560 * scale)), Math.Min(area.Height, (int)((removing ? 340 : 480) * scale)));
        AppWindow.MoveAndResize(new(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.IsResizable = presenter.IsMaximizable = false;
        AppWindow.Closing += (_, e) => e.Cancel = working;

        var earlier = installation.Earlier;
        InstallOptions_.Visibility = removing ? Visibility.Collapsed : Visibility.Visible;
        RemoveOptions.Visibility = removing ? Visibility.Visible : Visibility.Collapsed;
        if (removing)
        {
            (Headline.Text, Main.Content) = ("Uninstall Peerwave", "Uninstall");
            Intro.Text = "This removes the app and its shortcuts.";
        }
        else
        {
            var options = earlier ?? new(Installation.DefaultFolder);
            (Headline.Text, Main.Content) = earlier is null ? ("Install Peerwave", "Install") : ("Update Peerwave", "Update");
            Intro.Text = earlier is null ? $"Version {Version}. It is installed for you only, so no administrator is needed."
                : $"This updates {(installation.EarlierName is { } name and not "Peerwave" ? name + ", which is now called Peerwave," : "Peerwave")} to version {Version}. Your settings, torrents and VPN sign-ins stay.";
            Folder.Text = options.Folder;
            FolderRow.Visibility = earlier is null ? Visibility.Visible : Visibility.Collapsed;
            (StartMenu.IsChecked, DesktopIcon.IsChecked, Links.IsChecked) = (options.StartMenu, options.Desktop, options.Links);
        }
        Title = BarText.Text = Headline.Text;
    }

    async void OnBrowse(object sender, RoutedEventArgs e)
    {
        if ((await new FolderPicker(AppWindow.Id).PickSingleFolderAsync())?.Path is { } path)
            Folder.Text = Path.GetFileName(path).Equals("Peerwave", StringComparison.OrdinalIgnoreCase) ? path : Path.Combine(path, "Peerwave");
    }

    async void OnMain(object sender, RoutedEventArgs e)
    {
        if (installed is not null)
        {
            Process.Start(new ProcessStartInfo(installed) { WorkingDirectory = Path.GetDirectoryName(installed) })?.Dispose();
            Close();
            return;
        }
        Problem.IsOpen = false;
        Work(true);
        try
        {
            Installation.ThrowIfAnotherRuns();
            if (removing)
            {
                var data = RemoveData.IsChecked == true;
                await Task.Run(installation.Uninstall);
                Headline.Text = "Peerwave was uninstalled";
                Intro.Text = data ? await DeleteDataAsync() : "Your settings are still there if you install it again.";
                RemoveOptions.Visibility = Main.Visibility = Visibility.Collapsed;
            }
            else
            {
                var options = new InstallOptions(Folder.Text.Trim(), StartMenu.IsChecked == true, DesktopIcon.IsChecked == true, Links.IsChecked == true);
                var progress = new Progress<double>(v => Progress.Value = v);
                await Task.Run(() => installation.Install(AppContext.BaseDirectory, options, Version, progress));
                installed = Path.Combine(installation.Current!.Folder, Installation.Program);
                (Headline.Text, Main.Content) = ("Peerwave is installed", "Open Peerwave");
                Intro.Text = $"The app is in {installation.Current.Folder}." + (options.Links ? " To open torrent files and magnet links with it, choose it in Windows Settings, or under Settings in Peerwave." : "");
                InstallOptions_.Visibility = Visibility.Collapsed;
            }
            CloseButton.Content = "Close";
        }
        catch (Exception ex) when (Expected(ex))
        {
            (Problem.Message, Problem.IsOpen) = (ex.Message, true);
        }
        finally
        {
            Work(false);
        }
    }

    void Work(bool on)
    {
        working = on;
        Main.IsEnabled = CloseButton.IsEnabled = !on;
        Folder.IsEnabled = StartMenu.IsEnabled = DesktopIcon.IsEnabled = Links.IsEnabled = RemoveData.IsEnabled = !on;
        Progress.IsIndeterminate = removing;
        Progress.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnClose(object sender, RoutedEventArgs e) => Close();

    static async Task<string> DeleteDataAsync()
    {
        var folder = Program.DefaultDataDirectory;
        FormerName.MoveData(folder); // when the app was never opened under its new name
        if (!FormerName.HasData(folder))
            return "Your settings were deleted too.";
        var text = "Your settings were deleted too.";
        try
        {
            // Frees the device that Peerwave takes up in a Mullvad account.
            await using var vpn = new VpnService(folder);
            foreach (var saved in vpn.Saved.Where(v => v.Kind == VpnKind.Mullvad).ToList())
                await vpn.RemoveAsync(saved.Id).WaitAsync(TimeSpan.FromSeconds(15));
            if (vpn.Status.Message is { } warning)
                text += " " + warning;
        }
        catch (Exception)
        {
            text += " The device could not be removed from your Mullvad account. You can do that on Mullvad's website.";
        }
        await Task.Run(() => Directory.Delete(folder, true));
        return text;
    }

    static bool Expected(Exception ex) => ex is IOException or UnauthorizedAccessException or COMException or Win32Exception or System.Security.SecurityException;

    /// <summary>For --silent. Returns the exit code.</summary>
    public static int RunSilently(bool removing, string? folder)
    {
        try
        {
            Installation.ThrowIfAnotherRuns();
            var installation = new Installation();
            if (removing)
            {
                installation.Uninstall();
                return 0;
            }
            var options = installation.Earlier ?? new(Installation.DefaultFolder);
            installation.Install(AppContext.BaseDirectory, folder is null ? options : options with { Folder = Path.GetFullPath(folder) }, Version);
            return 0;
        }
        catch (Exception ex) when (Expected(ex))
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
