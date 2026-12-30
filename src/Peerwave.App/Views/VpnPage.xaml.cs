using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Peerwave.Core;
using Peerwave.Network.Mullvad;
using Peerwave.Network.Vpn;

namespace Peerwave.App.Views;

public sealed partial class VpnPage : Page
{
    sealed record Place(string Code, string Text)
    {
        public override string ToString() => Text;
    }

    /// <param name="User">Header of the user name box, or null to leave it out.</param>
    sealed record Choice(string Name, VpnKind Kind, string Hint, string Secret, string? User = null, string? Link = null, string? LinkText = null)
    {
        public override string ToString() => Name;
    }

    static Choice FromFiles(string name, string hint, string link, string linkText) => new(name, VpnKind.Files, hint, "Password", "User name", link, linkText);

    static readonly Choice[] Choices =
    [
        new("Mullvad", VpnKind.Mullvad, "Sign in with your account number. Peerwave takes up one of the five devices on your account.", "Account number"),
        FromFiles("NordVPN", "In your Nord Account, open NordVPN, then Advanced settings, then Set up NordVPN manually. Under Server recommendation, pick a server that allows P2P for each location you want, and download its WireGuard file. OpenVPN files work too, with the service credentials from your Nord Account. They are not your usual sign-in.", "https://my.nordaccount.com/dashboard/nordvpn/manual-configuration/server-recommendation/", "Open your Nord Account"),
        new("Private Internet Access", VpnKind.PrivateInternetAccess, "Sign in with the user name and password you use in the PIA app.", "Password", "User name, starting with p"),
        FromFiles("ExpressVPN", "ExpressVPN lets other apps connect with OpenVPN files. On its website, open Advanced setup, then Manual configuration. Download a file for each location you want, and use the user name and password shown there. They are not your usual ones.", "https://www.expressvpn.com/setup", "Open ExpressVPN setup"),
        FromFiles("Proton VPN", "On the Proton website, open Downloads and create a WireGuard configuration for each location you want.", "https://account.protonvpn.com/downloads", "Open Proton VPN downloads"),
        FromFiles("Surfshark", "On the Surfshark website, open VPN, then Manual setup. Create WireGuard files, or download OpenVPN files and use the user name and password shown there.", "https://my.surfshark.com/vpn/manual-setup/main", "Open Surfshark manual setup"),
        new("Another VPN, or my own server", VpnKind.Files, "Add the WireGuard (.conf) or OpenVPN (.ovpn) files you got from your provider or made for your own server. Look for \"manual setup\" or \"router setup\" on your provider's website.", "Password", "User name"),
    ];

    static VpnService Vpn => App.Host.Vpn;
    List<Place> places = [];
    string? placesFor;
    IReadOnlyList<VpnFile> files = [];
    bool filling, adding;

    public VpnPage()
    {
        InitializeComponent();
        foreach (var choice in Choices)
            Service.Items.Add(choice);
        Service.SelectedIndex = 0;
        Vpn.StatusChanged += _ => DispatcherQueue.TryEnqueue(Show);
        ActualThemeChanged += (_, _) => Show();
        Loaded += (_, _) =>
        {
            Show();
            _ = LoadAsync();
        };
        Show();
    }

    async Task LoadAsync()
    {
        if (Vpn.Active is not { } active)
            return;
        try
        {
            var list = await Vpn.GetServersAsync();
            List<Place> found = [new("", active.Kind == VpnKind.Files ? "Any of them" : "Automatic, near you")];
            foreach (var country in list.GroupBy(r => (r.CountryCode, r.Country)).OrderBy(g => g.Key.Country))
            {
                if (country.Key.Country.Length == 0)
                {
                    found.AddRange(country.Select(f => new Place(f.Id, f.City)));
                    continue;
                }
                found.Add(new(country.Key.CountryCode, country.Key.Country));
                foreach (var city in country.GroupBy(r => (r.CityCode, r.City)).OrderBy(g => g.Key.City))
                {
                    var name = city.Key.City.Length == 0 ? country.Key.Country : $"{country.Key.Country}, {city.Key.City}";
                    if (city.Key.City.Length > 0)
                        found.Add(new(city.Key.CityCode, name));
                    found.AddRange(city.OrderBy(r => r.Id).Select(r => new Place(r.Id, $"{name}, {r.Id}")));
                }
            }
            if (Vpn.Active?.Id != active.Id)
                return; // changed while the list was on its way
            (places, placesFor) = (found, active.Id);
            Show();
        }
        catch (Exception ex)
        {
            Log.Warn($"The VPN servers could not be listed: {ex.Message}");
        }
        try
        {
            await Vpn.RefreshAccountAsync();
        }
        catch (Exception ex)
        {
            Log.Warn($"The VPN account could not be checked: {ex.Message}");
        }
    }

    void Show()
    {
        filling = true;
        var status = Vpn.Status;
        var active = Vpn.Active;
        var retired = active?.Kind == VpnKind.NordVpn;
        if (placesFor != active?.Id)
            (places, placesFor) = ([], null);
        var direct = App.Host.Settings.Network == NetworkMode.Direct;
        static Visibility When(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;
        Adding.Visibility = When(active is null || adding);
        AddTitle.Text = active is null ? "Set up your VPN" : "Add another VPN";
        CancelButton.Visibility = When(active is not null);
        Connection.Visibility = AccountPanel.Visibility = When(active is not null);
        Place_.Visibility = When(active is not null && !retired && !(active.Kind == VpnKind.Files && active.Files.Count == 1));
        if (!Busy.IsActive)
        {
            Problem.IsOpen = status.Message is not null;
            Problem.Message = status.Message ?? "";
        }
        var on = status.State is VpnState.Connected;
        (Glyph.Glyph, Headline.Text) = status.State switch
        {
            VpnState.Connected => ("\uE72E", $"Connected to {status.Server?.Label}"),
            VpnState.Connecting => ("\uE895", "Connecting"),
            VpnState.Reconnecting => ("\uE895", "Reconnecting"),
            _ => ("\uE785", "Not connected"),
        };
        Glyph.Foreground = App.Brush(on ? "GoodBrush" : "CautionBrush");
        var through = active?.Kind == VpnKind.Files ? $"Through {active.Name}." : $"Server {status.Server?.Id}.";
        Detail.Text = status.State switch
        {
            VpnState.Connected when status.Exit is { Address: "" } => $"{through} The address others see could not be checked.",
            VpnState.Connected when status.Exit is { Verified: false } exit => $"The tunnel is up, but Mullvad's check did not recognise the address {exit.Address}.",
            VpnState.Connected when status.Exit is { } exit => $"Others see your torrents coming from {exit.Address}. {through}",
            VpnState.Connected => $"{through} Checking which address others see.",
            _ => direct ? "Torrents are using your own connection right now." : "Torrents are blocked until the tunnel is up.",
        };
        ConnectButton.Content = status.State is VpnState.Disconnected or VpnState.SignedOut ? "Connect" : "Disconnect";
        ConnectButton.IsEnabled = !retired;
        var location = active?.Location ?? "";
        LocationText.Text = "Chosen: " + (places.Find(p => p.Code == location)?.Text ?? (location.Length == 0 ? "Automatic" : location));
        Location.PlaceholderText = active?.Kind == VpnKind.Files ? "Name of a file" : "Country, city or server";

        if (!Chosen.Items.Cast<ComboBoxItem>().Select(i => (i.Tag, i.Content)).SequenceEqual(Vpn.Saved.Select(v => ((object)v.Id, (object)v.Name))))
        {
            Chosen.Items.Clear();
            foreach (var vpn in Vpn.Saved)
                Chosen.Items.Add(new ComboBoxItem { Content = vpn.Name, Tag = vpn.Id });
        }
        Chosen.SelectedItem = Chosen.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == active?.Id);
        AccountText.Text = active switch
        {
            { Mullvad: { } login } => $"This device is called {login.DeviceName} in your Mullvad account."
                + (Vpn.AccountExpiry is { } expiry ? expiry < DateTimeOffset.Now ? " Your account has no time left." : $" Paid until {expiry.LocalDateTime:D}." : ""),
            { Kind: VpnKind.Files } => active.Files.Count == 1 ? "Uses one file." : $"Uses {active.Files.Count} files, one for each location.",
            { Kind: VpnKind.NordVpn } => "This sign-in can no longer be used. You can remove it.",
            { User: { Length: > 0 } user } => $"Signed in as {user}.",
            _ => "Signed in.",
        };
        Mode.SelectedIndex = direct ? 1 : 0;
        Auto.IsOn = App.Host.Settings.VpnAutoConnect;
        filling = false;
    }

    // ---- Adding -----------------------------------------------------------------------------------------------

    void OnService(object sender, SelectionChangedEventArgs e)
    {
        if (Service.SelectedItem is not Choice choice)
            return;
        static Visibility When(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;
        var byFile = choice.Kind == VpnKind.Files;
        files = [];
        FileText.Text = "You can choose several files at once, or a zip.";
        Hint.Text = choice.Hint;
        HintLink.Visibility = When(choice.Link is not null);
        (HintLink.Content, HintLink.NavigateUri) = (choice.LinkText, choice.Link is null ? null : new Uri(choice.Link));
        FilePanel.Visibility = When(byFile);
        (User.Header, User.Text) = (choice.User ?? "", "");
        (Secret.Header, Secret.Password) = (choice.Secret, "");
        User.Visibility = When(choice.User is not null && !byFile);
        Secret.Visibility = When(!byFile); // for files, only once one of them turns out to need it
        AddButton.Content = byFile ? "Add and connect" : "Sign in";
        Privacy.Text = byFile ? "The files and any password are encrypted for your Windows user and are only used to connect to the servers in them. Commands inside a file are never run."
            : $"Your sign-in is encrypted for your Windows user and is only sent to {choice.Name}.";
    }

    async void OnChooseFiles(object sender, RoutedEventArgs e) => await App.Window.TryAsync(async () =>
    {
        var paths = await Interop.PickFilesAsync(App.Window, ".conf", ".ovpn", ".zip");
        if (paths.Count == 0)
            return;
        var (read, needLogin) = await Task.Run(() => VpnFiles.Read(paths) is var all ? (all, VpnFiles.NeedLogin(all)) : default);
        files = read;
        FileText.Text = files.Count <= 3 ? string.Join(", ", files.Select(f => f.Name)) : $"{files.Count} files: {files[0].Name}, {files[1].Name} and others";
        User.Visibility = Secret.Visibility = needLogin ? Visibility.Visible : Visibility.Collapsed;
    });

    void OnAddKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter && AddButton.IsEnabled)
            OnAdd(sender, e);
    }

    async void OnAdd(object sender, RoutedEventArgs e)
    {
        if (Service.SelectedItem is not Choice choice)
            return;
        var (user, secret, chosen) = (User.Text, Secret.Password, files);
        Problem.IsOpen = false;
        Work(true);
        string? failure = null;
        try
        {
            switch (choice.Kind)
            {
                case VpnKind.Mullvad:
                    try
                    {
                        await Vpn.AddMullvadAsync(secret);
                    }
                    catch (MullvadException ex) when (ex.Code == "MAX_DEVICES_REACHED")
                    {
                        if (!await FreeDeviceAsync(secret))
                            return;
                        await Vpn.AddMullvadAsync(secret);
                    }
                    break;
                case VpnKind.PrivateInternetAccess:
                    await Vpn.AddPrivateInternetAccessAsync(user, secret);
                    break;
                default:
                    await Vpn.AddFilesAsync(choice.Link is null ? "" : choice.Name, chosen, user, secret);
                    break;
            }
            adding = false;
            OnService(sender, null!); // empties the boxes
            await Vpn.ConnectAsync();
            _ = LoadAsync();
        }
        catch (Exception ex)
        {
            failure = ex is HttpRequestException or OperationCanceledException ? $"{choice.Name} could not be reached. Check your internet connection." : ex.Message;
        }
        finally
        {
            Work(false);
            Show();
            if (failure is not null)
                (Problem.Message, Problem.IsOpen) = (failure, true);
        }

        void Work(bool busy) => (AddButton.IsEnabled, Service.IsEnabled, ChooseButton.IsEnabled, Busy.IsActive) = (!busy, !busy, !busy, busy);
    }

    void OnNew(object sender, RoutedEventArgs e)
    {
        adding = true;
        Show();
        Service.Focus(FocusState.Programmatic);
    }

    void OnCancelAdd(object sender, RoutedEventArgs e)
    {
        adding = false;
        OnService(sender, null!);
        Show();
    }

    /// <summary>Mullvad allows five devices. The user picks which one to give up; nothing is removed without that.</summary>
    static async Task<bool> FreeDeviceAsync(string number)
    {
        var devices = await Vpn.GetDevicesAsync(number);
        var choice = new RadioButtons { Header = "Your account already has the most devices it can have. Choose one to log out:" };
        foreach (var device in devices)
            choice.Items.Add(new RadioButton { Content = $"{device.Name}{(device.Created is { } made ? $", added {made.LocalDateTime:d}" : "")}", Tag = device.Id });
        var dialog = new ContentDialog { Title = "Too many devices", Content = choice, PrimaryButtonText = "Log it out", CloseButtonText = "Cancel", IsPrimaryButtonEnabled = false };
        choice.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = choice.SelectedItem is not null;
        if (await App.Window.ShowAsync(dialog) != ContentDialogResult.Primary || choice.SelectedItem is not RadioButton { Tag: string id })
            return false;
        await Vpn.RemoveDeviceAsync(number, id);
        return true;
    }

    // ---- Changing ---------------------------------------------------------------------------------------------

    async void OnRemove(object sender, RoutedEventArgs e)
    {
        if (Vpn.Active is not { } active)
            return;
        var effect = (active.Kind == VpnKind.Mullvad ? "This device is removed from your Mullvad account. " : "The saved sign-in and files are deleted from this computer. ")
            + (Vpn.Saved.Count > 1 ? "Torrents stop until you connect through another VPN." : "Torrents stop until you set up a VPN again.");
        if (await App.Window.ConfirmAsync($"Remove {active.Name}?", effect, "Remove"))
            await App.Window.TryAsync(() => Vpn.RemoveAsync(active.Id));
        Show();
        _ = LoadAsync();
    }

    async void OnChosen(object sender, SelectionChangedEventArgs e)
    {
        if (filling || Chosen.SelectedItem is not ComboBoxItem { Tag: string id } || id == Vpn.Active?.Id)
            return;
        await App.Window.TryAsync(() => Vpn.UseAsync(id));
        Show();
        _ = LoadAsync();
    }

    void OnConnect(object sender, RoutedEventArgs e) => _ = App.Window.TryAsync(Vpn.Status.State is VpnState.Disconnected ? Vpn.ConnectAsync : Vpn.DisconnectAsync);

    void OnLocationFocus(object sender, RoutedEventArgs e) => Suggest("");
    void OnLocationTyped(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs e)
    {
        if (e.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
            Suggest(sender.Text);
    }

    void Suggest(string text)
    {
        var words = text.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        // Without any words, countries are enough; hundreds of servers would bury them.
        Location.ItemsSource = places.Where(p => words.Length == 0 ? !p.Text.Contains(',') || p.Code.Length == 0 || Vpn.Active?.Kind == VpnKind.Files : words.All(w => p.Text.Contains(w, StringComparison.CurrentCultureIgnoreCase))).Take(60).ToList();
        Location.IsSuggestionListOpen = true;
    }

    async void OnLocationChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs e)
    {
        if (e.SelectedItem is not Place place)
            return;
        await App.Window.TryAsync(() => Vpn.SetLocationAsync(place.Code));
        sender.Text = "";
        Show();
    }

    async void OnMode(object sender, SelectionChangedEventArgs e)
    {
        if (filling || Mode.SelectedIndex < 0)
            return;
        var direct = Mode.SelectedIndex == 1;
        if (direct == (App.Host.Settings.Network == NetworkMode.Direct))
            return; // the control reports the choice it was given a moment late
        if (direct && !await App.Window.ConfirmAsync("Use your own connection for torrents?", "Everyone in a swarm will be able to see your real internet address, and so will your internet provider. Torrents that are running continue at once.", "Turn the VPN rule off"))
        {
            Show();
            return;
        }
        await ChangeAsync(s => s.Network = direct ? NetworkMode.Direct : NetworkMode.VpnOnly);
        Show();
    }

    void OnAuto(object sender, RoutedEventArgs e)
    {
        if (!filling && Auto.IsOn != App.Host.Settings.VpnAutoConnect)
            _ = ChangeAsync(s => s.VpnAutoConnect = Auto.IsOn);
    }

    static Task ChangeAsync(Action<AppSettings> change) => App.Window.TryAsync(async () =>
    {
        var next = App.Host.Settings.Clone();
        change(next);
        await Task.Run(() => App.Host.ApplySettingsAsync(next));
    });
}
