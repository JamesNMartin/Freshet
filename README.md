# WinTorrent

A BitTorrent client for Windows 11, written in C# on .NET 11 and WinUI 3, with a Mullvad VPN tunnel built into the app.

It covers the feature set people know from qBittorrent, but it is original code with its own design. It is an independent project, not affiliated with qBittorrent or Mullvad VPN AB.

## The VPN

Sign in with your Mullvad account number on the VPN page. From then on:

- **Only torrents use the tunnel.** WireGuard and a small TCP/IP stack run inside the app. No network adapter is installed, no Windows routes change, and no administrator rights are needed. Your browser and other programs keep their normal connection.
- **No tunnel means no traffic.** Peers, trackers, DHT, name lookups, feeds, search and mail all go through one network layer. When the tunnel is down, that layer refuses, instead of falling back to your own connection. You can switch this rule off on the VPN page.
- **Your sign-in is encrypted** with Windows DPAPI, so only your Windows user can read it. The account number is only sent to Mullvad.

What does not go through the tunnel:

- Signing in to Mullvad and fetching its server list, which have to happen before there is a tunnel.
- Torznab indexers on this computer or your home network.
- Web pages you open from the app, which open in your browser.
- Programs you set up to run when a torrent is added or finishes.

Good to know:

- WinTorrent registers as a device of its own and takes up one of the five on your account. Signing out removes it.
- Mullvad does not forward ports, so other peers cannot connect to you. Downloads work, but you may upload to fewer peers.
- If the Mullvad app is also connected, the torrent tunnel should run inside its tunnel, which is slower. This has not been tested.

## Features

- Torrent files, magnet links, v1, v2 and hybrid torrents, DHT, peer exchange, uTP and encryption
- Categories with subcategories, tags, tracker filters, queueing, speed limits with a schedule, share limits, super seeding, in-order download
- File priorities, renaming, moving, re-checking, a folder for unfinished downloads, creating torrents
- RSS feeds with download rules
- Search through Torznab indexers (Jackett, Prowlarr) and Python search plugins
- A web interface, with an API that follows the qBittorrent Web API
- Peer countries and host names, a built-in tracker, cookies for private sites, dynamic DNS, deleting to the Recycle Bin
- Watched folders, running programs, mail, block lists, proxies, a lock password, finish actions

### Not included

I2P, WebTorrent, most of libtorrent's fine tuning options (this app uses another engine), flag pictures in the peer list, colour themes beyond light, dark and an accent colour, update checks, and languages other than English.

## Build and run

You need Windows 11 and the .NET 11 SDK.

```powershell
dotnet publish src/WinTorrent.App -c Release -o artifacts/WinTorrent
```

### Visual Studio

Open `WinTorrent.slnx` in Visual Studio 2026 with the .NET desktop and WinUI workloads. `WinTorrent.App` is the project to start; choose `x64` and press F5. The second launch profile keeps test data in `artifacts/debug-data`, apart from your real settings. To make a release, right-click the project, choose Publish, and use the `Release-x64` profile.

### Running it

The release ends up in `artifacts/WinTorrent`. Start `artifacts/WinTorrent/WinTorrent.exe`. The folder is self-contained and can be copied anywhere.

Command line: `WinTorrent.exe [--data folder] [--minimized] [torrent files or links]`. Settings and torrents are kept in `%LOCALAPPDATA%\WinTorrent` unless `--data` says otherwise.

Search plugins need Python 3. A plugin is a program that runs with your rights, so only install ones you trust.

## Tests

```powershell
dotnet run --project tests/WinTorrent.Tests -- -parallelMode none
```

The tunnel and session tests talk to a real WireGuard peer in the Linux kernel, so they need WSL. Set `WINTORRENT_SLOW_TESTS=1` to include the test that waits for a key change. `WINTORRENT_ONLINE_TESTS=1` adds one that downloads the country list.

## Layout

| Folder | Content |
| --- | --- |
| `src/WinTorrent.Network` | WireGuard, the TCP/IP stack, DNS, proxies and the Mullvad client |
| `src/WinTorrent.Core` | Torrent session, settings, feeds, search, automation and the web interface |
| `src/WinTorrent.App` | The WinUI 3 app |
| `third_party/MonoTorrent` | The BitTorrent engine, with the changes listed in its `PATCHES.md` |

Licences of the parts by others are in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
