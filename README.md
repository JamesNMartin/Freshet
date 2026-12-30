# Peerwave

A BitTorrent client for Windows 11, written in C# on .NET 11 and WinUI 3, with a VPN tunnel built into the app. It works with Mullvad, NordVPN, Private Internet Access, ExpressVPN and any other service that offers WireGuard or OpenVPN files.

It covers the feature set people know from qBittorrent, but it is original code with its own design. It is an independent project, not affiliated with qBittorrent or any VPN provider.

## The VPN

Set up your VPN on the VPN page. From then on:

- **Only torrents use the tunnel.** WireGuard, OpenVPN and a small TCP/IP stack run inside the app. No network adapter is installed, no Windows routes change, and no administrator rights are needed. Your browser and other programs keep their normal connection.
- **No tunnel means no traffic.** Peers, trackers, DHT, name lookups, feeds, search, mail and update checks all go through one network layer. When the tunnel is down, that layer refuses, instead of falling back to your own connection. You can switch this rule off on the VPN page.
- **Your sign-ins and files are encrypted** with Windows DPAPI, so only your Windows user can read them.

| Service | How to set it up |
| --- | --- |
| Mullvad | Account number |
| NordVPN | WireGuard or OpenVPN files from your Nord Account, under Set up NordVPN manually |
| Private Internet Access | User name and password |
| ExpressVPN | OpenVPN files, with the user name and password from its manual setup page |
| Proton VPN, Surfshark and most others | WireGuard or OpenVPN files from the provider's website |
| Your own server | A WireGuard (`.conf`) or OpenVPN (`.ovpn`) file |

You can add several files at once, or a zip, and each file becomes a location. You can also save several VPNs and switch between them. One is used at a time.

The Mullvad sign-in has been used with a real account. Private Internet Access was tested with its real server list but with a stand-in for the sign-in, and OpenVPN against a real OpenVPN 2.6 server.

What does not go through the tunnel:

- Signing in to the VPN service, fetching its server list, registering a key and looking up a server's name, which have to happen before there is a tunnel.
- Torznab indexers on this computer or your home network.
- Web pages you open from the app, which open in your browser.
- Programs you set up to run when a torrent is added or finishes.

Good to know:

- With Mullvad, Peerwave registers as a device of its own and takes up one of the five on your account. Removing the VPN from Peerwave removes the device.
- Versions up to 0.7.0 could sign in to NordVPN with an access token. Later versions cannot: add files from your Nord Account instead, then remove the old sign-in. Torrents stay blocked until you do, unless you turned the VPN rule off.
- Most VPNs do not forward ports, so other peers cannot connect to you. Downloads work, but you may upload to fewer peers. If your provider gives you a fixed forwarded port, enter it as the port for incoming connections. Port forwarding by Private Internet Access is not supported.
- OpenVPN files cannot use `tap`, static keys, a proxy, one-time codes, password-protected private keys or modified versions of the protocol. Peerwave says so when you add such a file. Scripts and commands in a file are never run.
- IKEv2, L2TP, SSTP and the providers' own protocols, such as Lightway, are not supported.
- If your VPN's own app is also connected, the torrent tunnel should run inside its tunnel, which is slower. This has not been tested.

## Features

- Torrent files, magnet links, v1, v2 and hybrid torrents, DHT, peer exchange, uTP and encryption
- Categories with subcategories, tags, tracker filters, queueing, speed limits with a schedule, share limits, super seeding, in-order download
- File priorities, renaming, moving, re-checking, a folder for unfinished downloads, creating torrents
- RSS feeds with download rules
- Search through Torznab indexers (Jackett, Prowlarr) and Python search plugins
- A web interface, with an API that follows the qBittorrent Web API
- Peer countries and host names, a built-in tracker, cookies for private sites, dynamic DNS, deleting to the Recycle Bin
- Watched folders, running programs, mail, block lists, proxies, a lock password, finish actions
- A daily look for a new version, which shows a link to its release page. It never downloads or installs anything, and can be turned off in Settings, under About

### Not included

I2P, WebTorrent, most of libtorrent's fine tuning options (this app uses another engine), flag pictures in the peer list, colour themes beyond light, dark and an accent colour, installing updates by itself, and languages other than English.

## Download

Releases are on the [releases page](../../releases). Peerwave needs 64-bit Windows 11.

- **Setup** installs for your account, without administrator rights. Run a newer one to update; Peerwave shows a link when there is one. Uninstall it in Windows Settings, under Apps. `--silent` asks nothing, and `--folder <folder>` chooses the place.
- **The zip** runs from any folder without installing. It uses the same settings as the installed app.

The app was called WinTorrent up to 0.5.0, and then Freshet up to 0.7.1. Peerwave takes over the settings, torrents and VPN sign-ins of both the first time it starts, and its setup replaces an installed Freshet or WinTorrent. If one of them was your default for torrent files or magnet links, choose Peerwave in Windows Settings once.

The files are not signed, so Windows may warn you the first time.

## Build and run

You need Windows 11 and the .NET 11 SDK.

```powershell
dotnet publish src/Peerwave.App -c Release -o artifacts/Peerwave
```

### Visual Studio

Open `Peerwave.slnx` in Visual Studio 2026 with the .NET desktop and WinUI workloads. `Peerwave.App` is the project to start; choose `x64` and press F5. The second launch profile keeps test data in `artifacts/debug-data`, apart from your real settings. To make a release, right-click the project, choose Publish, and use the `Release-x64` profile.

### Running it

The release ends up in `artifacts/Peerwave`. Start `artifacts/Peerwave/Peerwave.exe`. The folder is self-contained and can be copied anywhere.

Command line: `Peerwave.exe [--data folder] [--minimized] [torrent files or links]`. Settings and torrents are kept in `%LOCALAPPDATA%\Peerwave` unless `--data` says otherwise.

### Publishing a release

Change the version in `Directory.Build.props` and push to `main`. GitHub Actions then builds and tests the app, and publishes the setup program and the zip as a new release. `./package.ps1` builds the same files on your computer, in `artifacts`. Pushes that keep the version are only built and tested.

### Search plugins

Search plugins need Python 3. A plugin is a program that runs with your rights, so only install ones you trust. Plugins are only downloaded from `https` addresses.

### Web interface

Whoever signs in can save downloads only in folders you chose in the app: those for downloads, categories, feeds and watched folders, and the ones you list in Settings, under Remote access. Everything inside them is allowed too, so don't list a whole system drive.

To use it from other devices, create a certificate on the same page. Without one, the password crosses your network unencrypted.

### Running a program

Settings can start a program when a torrent is added or finished. `%N`, `%F` and the others are filled in as single arguments. Where they would be read as commands, as in `cmd`, batch files, `powershell -Command` or `bash -c`, special characters are replaced with `_`, because a torrent's name is chosen by strangers. Scripts can read the unchanged values from these variables instead:

`PEERWAVE_NAME`, `PEERWAVE_CATEGORY`, `PEERWAVE_TAGS`, `PEERWAVE_PATH`, `PEERWAVE_SAVE_PATH`, `PEERWAVE_SIZE`, `PEERWAVE_TRACKER`, `PEERWAVE_HASH_V1`, `PEERWAVE_HASH_V2`, `PEERWAVE_ID`

In PowerShell that is `$env:PEERWAVE_NAME`. Don't use `%PEERWAVE_NAME%` in a batch file: `cmd` would run commands inside it.

### Packages

`packages.lock.json` lists every NuGet package with its hash, and GitHub Actions builds with nothing else. After changing a package, run `dotnet restore` and commit the changed lock files.

## Tests

```powershell
dotnet run --project tests/Peerwave.Tests -- -parallelMode none
```

The tunnel and session tests talk to a real WireGuard peer in the Linux kernel, so they need WSL. The OpenVPN tests talk to a real OpenVPN server in WSL, too. Tests whose server is missing are skipped. Set `PEERWAVE_SLOW_TESTS=1` to include the test that waits for a key change. `PEERWAVE_ONLINE_TESTS=1` adds those that download the country list and the server list of Private Internet Access.

`tests/installer.ps1` runs the real setup program: it installs, updates from WinTorrent 0.5.0 and Freshet 0.7.1, and uninstalls. It deletes the settings in your account, so leave it to GitHub Actions, which runs it on every pull request and before every release.

## Layout

| Folder | Content |
| --- | --- |
| `src/Peerwave.Network` | WireGuard, OpenVPN, the TCP/IP stack, DNS, proxies and the VPN services |
| `src/Peerwave.Core` | Torrent session, settings, feeds, search, automation and the web interface |
| `src/Peerwave.App` | The WinUI 3 app, which also installs and removes itself |
| `src/Peerwave.Setup` | The setup file: unpacks the app and starts its setup window |
| `third_party/MonoTorrent` | The BitTorrent engine, with the changes listed in its `PATCHES.md` |

Peerwave's own code is under the [MIT licence](LICENSE). Licences of the parts by others are in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). What the app stores and sends is in the [privacy policy](PRIVACY.md).
