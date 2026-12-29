# Microsoft Store listing (draft)

Nothing here has been submitted. It leaves out the names of other torrent clients and of VPN services on purpose. The rules behind each choice are in [readiness.md](readiness.md).

## Fields

| Field | Text |
| --- | --- |
| Product name | Freshet |
| Category | Utilities & tools |
| Price | Free |
| Privacy policy | `https://github.com/JamesNMartin/Freshet/blob/main/PRIVACY.md`, once it is on `main` |
| Website | `https://github.com/JamesNMartin/Freshet` |
| Support | `https://github.com/JamesNMartin/Freshet/issues` |
| Collects or sends personal information | Yes. The app sends VPN sign-ins to the VPN service, and an internet address is visible to peers |
| Depends on non-Microsoft drivers or services | No |
| Architecture | x64 |

## Short description

> A torrent client for Windows 11 with a VPN tunnel built in. Only your torrents use the tunnel, and they stop when it is down. Bring your own VPN subscription or server.

## Description

> Freshet needs a VPN subscription or VPN server of your own for its built-in tunnel. It does not include one. You can also turn the tunnel off and use your normal connection.
>
> Freshet downloads and shares files with the BitTorrent protocol. It suits large files that their makers offer as torrents, such as Linux systems, open data sets, free software and public domain films.
>
> A TUNNEL JUST FOR TORRENTS
> Add a WireGuard or OpenVPN file from your VPN service or your own server. Freshet opens the tunnel inside the app, so your browser and other programs keep their normal connection. No network adapter is installed and no administrator rights are needed. When the tunnel is down, torrents wait instead of switching to your own connection.
>
> EVERYTHING IN ITS PLACE
> Sort torrents with categories and tags, choose which files to download first, set speed limits by the clock, and decide when sharing stops.
>
> FOLLOW WHAT YOU PUBLISH OR SUBSCRIBE TO
> Read RSS feeds, let rules pick up new items, watch folders for torrent files, and make torrents of your own files.
>
> PRIVATE BY DESIGN
> No account, no ads, no analytics. VPN sign-ins are encrypted for your Windows user.
>
> GOOD TO KNOW
> A VPN does not make you anonymous, and peers and trackers always see the address your torrents use. Most VPNs do not let other peers connect to you, so uploads can be slower. Tunnels that need a one-time code, tap mode or a provider's own protocol are not supported.
>
> Only download and share files that you have the right to. Freshet is an independent project and is not affiliated with or endorsed by any VPN service, the WireGuard project, OpenVPN Inc. or the makers of any other torrent client.

## Product features

- VPN tunnel inside the app, for torrents only
- Torrents stop when the tunnel is down
- WireGuard and OpenVPN files from your VPN service or your own server
- Torrent files and magnet links, including v2 and hybrid torrents
- Categories, tags, queueing and share limits
- Speed limits with a schedule
- RSS feeds with download rules
- Create torrents of your own files
- Light and dark mode
- No ads, no account, no analytics

## Search terms

At most seven, 40 characters each and 21 different words in all.

`torrent client`, `torrent downloader`, `magnet link`, `peer to peer`, `file sharing`, `seeding`, `rss downloader`

## Copyright and trademark info

> WireGuard is a registered trademark of Jason A. Donenfeld. OpenVPN is a registered trademark of OpenVPN Inc. Freshet is not affiliated with either.

## Licence terms

Fill in the first sentence once a licence is chosen.

> Freshet's own code is licensed under [LICENCE]. The app includes the Windows App SDK, © Microsoft Corporation, under the Microsoft Software License Terms. You may use those parts only as part of Freshet, and may not reverse engineer them, except where the law allows it, or distribute them on their own. They come without warranty from Microsoft. Notices for other included software are in THIRD-PARTY-NOTICES.md, which comes with the app.

## Notes for certification

> Freshet is a BitTorrent client. It contains no content, no list of torrents and no links to any.
> To test without a VPN: open VPN and choose "Do not use the VPN: torrents use my own connection". Then add the torrent file of a current Ubuntu release from ubuntu.com.
> The tunnel is user-mode code inside the app. It installs no driver, service or network adapter.
> For an MSIX package, runFullTrust is needed because this is a WinUI 3 desktop app that reads and writes files in folders the user chooses, accepts connections from peers, and can start a program the user has set up.

## Screenshots to take

At least one is needed and four are recommended. Use only torrents that are clearly free to share, such as Ubuntu, Debian or Blender's open films, and hide real addresses.

1. The torrent list with a few Linux downloads
2. The VPN page, connected through a file, with no VPN service's name or logo
3. File priorities of one torrent
4. The speed schedule in Settings
