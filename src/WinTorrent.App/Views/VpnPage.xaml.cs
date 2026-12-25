using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using WinTorrent.Core;
using WinTorrent.Network.Mullvad;

namespace WinTorrent.App.Views;

public sealed partial class VpnPage : Page
{
    sealed record Place(string Code, string Text)
    {
        public override string ToString() => Text;
    }

    static VpnService Vpn => App.Host.Vpn;
    List<Place> places = [];
    bool filling;

    public VpnPage()
    {
        InitializeComponent();
        Vpn.StatusChanged += _ => DispatcherQueue.TryEnqueue(Show);
        ActualThemeChanged += (_, _) => Show();
        Loaded += (_, _) =>
        {
            Show();
            if (Vpn.IsSignedIn)
                _ = LoadAsync();
        };
        Show();
    }

    async Task LoadAsync()
    {
        try
        {
            var list = await Vpn.GetRelaysAsync();
            places = [new("", "Automatic, near you"), .. list.Relays.GroupBy(r => (r.CountryCode, r.Country)).OrderBy(g => g.Key.Country).SelectMany(country => (Place[])
            [
                new(country.Key.CountryCode, country.Key.Country), .. country.GroupBy(r => (r.CityCode, r.City)).OrderBy(g => g.Key.City).SelectMany(city => (Place[])
                    [new(city.Key.CityCode, $"{country.Key.Country}, {city.Key.City}"), .. city.OrderBy(r => r.Hostname).Select(r => new Place(r.Hostname, $"{country.Key.Country}, {city.Key.City}, {r.Hostname}"))]),
            ])];
            Show();
        }
        catch (Exception ex)
        {
            Log.Warn($"Mullvad's servers could not be listed: {ex.Message}");
        }
        try
        {
            await Vpn.RefreshAccountAsync();
        }
        catch (Exception ex)
        {
            Log.Warn($"The Mullvad account could not be checked: {ex.Message}");
        }
    }

    void Show()
    {
        filling = true;
        var status = Vpn.Status;
        var direct = App.Host.Settings.Network == NetworkMode.Direct;
        Visibility When(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;
        SignIn.Visibility = When(!Vpn.IsSignedIn);
        Connection.Visibility = Place_.Visibility = AccountPanel.Visibility = When(Vpn.IsSignedIn);
        Problem.IsOpen = status.Message is not null;
        Problem.Message = status.Message ?? "";
        var on = status.State is VpnState.Connected;
        (Glyph.Glyph, Headline.Text) = status.State switch
        {
            VpnState.Connected => ("\uE72E", $"Connected to {status.Relay?.City}, {status.Relay?.Country}"),
            VpnState.Connecting => ("\uE895", "Connecting"),
            VpnState.Reconnecting => ("\uE895", "Reconnecting"),
            _ => ("\uE785", "Not connected"),
        };
        Glyph.Foreground = App.Brush(on ? "GoodBrush" : "CautionBrush");
        Detail.Text = status.State switch
        {
            VpnState.Connected when status.Exit is { IsMullvad: true } exit => $"Others see your torrents coming from {exit.Address}. Server {status.Relay?.Hostname}.",
            VpnState.Connected when status.Exit is { } exit => $"The tunnel is up, but Mullvad's check did not recognise the address {exit.Address}.",
            VpnState.Connected => $"Server {status.Relay?.Hostname}. Checking which address others see.",
            _ => direct ? "Torrents are using your own connection right now." : "Torrents are blocked until the tunnel is up.",
        };
        ConnectButton.Content = status.State is VpnState.Disconnected or VpnState.SignedOut ? "Connect" : "Disconnect";
        var location = App.Host.Settings.VpnLocation;
        LocationText.Text = "Chosen: " + (places.Find(p => p.Code == location)?.Text ?? (location.Length == 0 ? "Automatic, near you" : location));
        AccountText.Text = $"This device is called {Vpn.DeviceName} in your Mullvad account."
            + (Vpn.AccountExpiry is { } expiry ? expiry < DateTimeOffset.Now ? " Your account has no time left." : $" Paid until {expiry.LocalDateTime:D}." : "");
        Mode.SelectedIndex = direct ? 1 : 0;
        Auto.IsOn = App.Host.Settings.VpnAutoConnect;
        filling = false;
    }

    void OnAccountKey(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
            OnSignIn(sender, e);
    }

    async void OnSignIn(object sender, RoutedEventArgs e)
    {
        var number = Account.Password;
        (SignInButton.IsEnabled, Busy.IsActive, Problem.IsOpen) = (false, true, false);
        try
        {
            try
            {
                await Vpn.SignInAsync(number);
            }
            catch (MullvadException ex) when (ex.Code == "MAX_DEVICES_REACHED")
            {
                if (!await FreeDeviceAsync(number))
                    return;
                await Vpn.SignInAsync(number);
            }
            Account.Password = "";
            await Vpn.ConnectAsync();
            _ = LoadAsync();
        }
        catch (Exception ex)
        {
            (Problem.Message, Problem.IsOpen) = (ex is HttpRequestException ? "Mullvad could not be reached. Check your internet connection." : ex.Message, true);
        }
        finally
        {
            (SignInButton.IsEnabled, Busy.IsActive) = (true, false);
        }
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

    async void OnSignOut(object sender, RoutedEventArgs e)
    {
        if (await App.Window.ConfirmAsync("Sign out of Mullvad?", "This device is removed from your account and torrents stop until you sign in again.", "Sign out"))
            await App.Window.TryAsync(Vpn.SignOutAsync);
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
        Location.ItemsSource = places.Where(p => words.Length == 0 ? !p.Text.Contains(',') || p.Code.Length == 0 : words.All(w => p.Text.Contains(w, StringComparison.CurrentCultureIgnoreCase))).Take(60).ToList();
        Location.IsSuggestionListOpen = true;
    }

    async void OnLocationChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs e)
    {
        if (e.SelectedItem is not Place place)
            return;
        await ChangeAsync(s => s.VpnLocation = place.Code);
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
