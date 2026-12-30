# Peerwave privacy policy

Last updated: 30 December 2026. Describes Peerwave 0.8.2, and says where earlier versions differ. The app was called Freshet up to 0.7.1, and WinTorrent up to 0.5.0.

Peerwave is a BitTorrent client for Windows. This policy says what it keeps on your computer, what it sends, and to whom.

## In short

- The people who make Peerwave receive nothing from the app. It has no account, no advertising, no analytics and no crash reporting, and we run no server that it talks to. Its check for new versions asks GitHub.
- Your settings, torrent list and VPN sign-ins stay on your computer.
- BitTorrent is not anonymous. The trackers and peers of a torrent see an internet address and what is being shared. With the VPN on, that is the address of the VPN server. Without it, it is your own.
- Peerwave talks to other companies only to do what you use it for, such as signing in to your VPN service. They are listed below, and their own privacy policies apply to what they receive.

## What is kept on your computer

Peerwave keeps its data in `%LOCALAPPDATA%\Peerwave`, or in the folder you choose with `--data`. The first time it starts, it moves the data that Freshet or WinTorrent kept beside it to that folder.

| What | Protection |
| --- | --- |
| VPN sign-ins: account number, device name and key (Mullvad), user name and password (Private Internet Access), and the VPN files you add with their user name and password | Encrypted with Windows DPAPI for your Windows user |
| Passwords for mail, the proxy, dynamic DNS and the web interface's certificate, keys of search indexers, and cookies you enter | Encrypted with Windows DPAPI for your Windows user |
| The lock password, and the password and key of the web interface | Only a hash is kept, not the password |
| Other settings, including mail addresses, user names, folders, banned peers and programs to run | Not encrypted |
| Your torrents: names, magnet links, trackers, folders, categories, tags, dates, and amounts sent and received | Not encrypted |
| Feeds, their articles and your download rules | Not encrypted |
| Downloaded lists of VPN servers and of countries, and search plugins you install | Not encrypted |
| A log of what the app did, with torrent names, VPN server names and errors, and sometimes internet addresses. It is about 1 MB, and one older file of that size is kept | Not encrypted |

Addresses of feeds and trackers can contain a personal key from the site they belong to. Those addresses are not encrypted.

Versions up to 0.7.0 could also sign in to NordVPN. They sent your access token to `api.nordvpn.com` once, kept the key it returned with your other VPN sign-ins, and asked there for the server list. Later versions contact NordVPN only through the servers in files you add. A key saved before stays encrypted on your computer, unused, until you remove that VPN.

What you search for is not saved by Peerwave.

Files you download are saved where you choose. If you turn it on, copies of `.torrent` files go to a folder you choose too.

## What is sent, and to whom

### Always over your own connection

These are needed before there is a tunnel, or stay on your own network. What VPN services get to sign you in and list servers says nothing about your torrents.

| To | What | When |
| --- | --- | --- |
| Mullvad (`api.mullvad.net`) | Your account number and a public key made for this device | When you sign in, connect, check the account or remove the VPN |
| Private Internet Access (`privateinternetaccess.com`, `piaservers.net` and the chosen server) | Your user name and password, the session they give, and a public key for each connection | When you sign in and connect |
| The VPN server you use, including those in files you add | Your user name and password if the server asks for them, and your encrypted torrent traffic | While connected |
| The name service your computer normally uses | The names of the servers above | When connecting |
| Search indexers on this computer or your home network | Your search words and the indexer's key | When you search |

Each of these also sees your own internet address, as with any connection.

### Over the torrent connection

This traffic goes through the VPN tunnel. While the tunnel is down it is blocked, unless you have chosen on the VPN page to use your own connection. If you set up a proxy, it goes through that too.

| To | What | When |
| --- | --- | --- |
| Trackers of your torrents | Which torrent, how much you have sent and received, a port, and a random identifier for the session | While a torrent runs |
| Other peers | The parts of the torrent you have, the data itself, and an identifier that shows the app is Peerwave | While a torrent runs |
| The DHT, a public network that finds peers without a tracker. It starts from public servers such as `router.bittorrent.com` and `dht.transmissionbt.com` | Which torrents you look for or share | While DHT is on, which it is at first |
| Name services: your VPN's, or Quad9 and Cloudflare if the VPN names none | Names of trackers and sites. If you turn on host names of peers, the addresses of peers | When needed |
| Mullvad (`am.i.mullvad.net`) or Cloudflare (`www.cloudflare.com`) | A request with no content, which shows the address others see | After the tunnel connects |
| DB-IP (`download.db-ip.com`) | A request for the country list. Peers are looked up on your computer, not at DB-IP | About once a month, while showing countries is on, which it is at first |
| GitHub (`github.com`) | A request for the page of the latest release, which names the app Peerwave but not your version | When Peerwave starts and about once a day, while looking for new versions is on, which it is at first, and when you check by hand |
| Feeds, tracker lists, search sites, search plugins and torrent links you add | The request, your search words, and any key or cookie you set for that site | When you use them |
| Your mail server | Your sign-in and a message with the torrent's name, size and folder | If you set up mail |
| DynDNS or No-IP, and `checkip.dyndns.org` | Your sign-in, host name and current address | If you set up dynamic DNS |

Without the VPN, Peerwave may also look for peers on your home network and ask your router to open a port. You can switch both off.

### To others you let in

- **Web interface.** It is off until you turn it on and set a password. Whoever signs in can see and control your torrents, read the log, and read and change most settings, but not your passwords. Since 0.8.2 it can only save downloads in folders you chose in the app. If you open it to your network without a certificate, that traffic is not encrypted. Peerwave can make a certificate for you, whose key stays on your computer.
- **Built-in tracker.** It is off until you turn it on. It tells peers of the torrents it serves about each other.
- **Search plugins and programs you choose to run** are not part of Peerwave. They run with your rights on your computer, and what they do is up to them.

## Windows and Microsoft

Peerwave contains the Windows App SDK and .NET from Microsoft. Windows and these components may send diagnostic data to Microsoft, depending on your Windows settings. Peerwave neither receives nor controls it. See the [Microsoft privacy statement](https://aka.ms/privacy). If you get Peerwave from the Microsoft Store or from GitHub, they process your download under their own policies.

## Your choices

- Remove a VPN on the VPN page. Its sign-in is deleted from your computer, and for Mullvad, Peerwave also removes the device from your account.
- Turn off DHT, peer exchange, local peer discovery, peer countries, feeds, mail, dynamic DNS, the look for new versions and the web interface in Settings.
- Delete everything by choosing "Also delete my settings, torrent list and VPN sign-ins" when you uninstall, or by deleting the data folder. If you leave that choice off, the data stays. Your downloaded files always stay.

Because we receive no data about you, we have none to show, correct or delete. For data held by your VPN service or another company above, ask that company.

## Children

Peerwave is not meant for children, and we do not knowingly collect data about them.

## Changes and contact

Changes to this policy are published in this file, and its history shows every earlier version. Questions: open an issue at https://github.com/JamesNMartin/Freshet/issues. Issues are public, so leave out personal details.
