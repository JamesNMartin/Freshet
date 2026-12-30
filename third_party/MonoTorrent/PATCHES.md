# Vendored MonoTorrent

Source: https://github.com/alanmcgovern/monotorrent at commit `d66fb44` (MIT, see LICENSE).
Tests, samples and packaging targets are omitted, and the projects target `net11.0`.

Changes, all made so that no socket or DNS query can escape the network Peerwave selects:

| File | Change |
| --- | --- |
| `MonoTorrent.Connections/.../UdpListener.cs` | `SendAsync(..., dontFragment)` is virtual and `ProcessDatagram` is protected, so a listener can run on a non-OS transport |
| `MonoTorrent/MonoTorrent.Connections/NetworkHooks.cs` | New. Replaceable host resolver |
| `MonoTorrent.Dht/.../InitialiseTask.cs` | Uses `NetworkHooks` rather than `System.Net.Dns` |
| `MonoTorrent.Trackers/.../IUdpTrackerChannel.cs` | New. Replaceable datagram channel |
| `MonoTorrent.Trackers/.../UdpTrackerConnection.cs` | Uses the channel rather than a private `UdpClient` |
| `GitInfoHelper.cs` | Fixed version; peer ID prefix `WN` so peers see Peerwave, not MonoTorrent |

Upstream bugs fixed here:

| File | Fix |
| --- | --- |
| `MonoTorrent.Client/.../TorrentManager.cs`, `DiskManager.cs` | Moving a finished file gave it the partial-file suffix, because a relative path was compared with an absolute one |
| `MonoTorrent.Connections/.../Utp/UtpClock.cs` | The microsecond clock overflowed after about 21 days of system uptime |
| `MonoTorrent.Connections/.../Utp/UtpPeerConnection.cs` | `CanReconnect` was always false, so an outgoing uTP peer was forgotten after one disconnect |
| `MemoryCache.cs`, `DiskManager.cs` | `FlushAsync` skipped blocks that existed only in the memory cache, so a finished file could have holes on disk |
| `DiskWriter.cs`, `DiskManager.cs` | A write during a move could recreate the file at its old path |
| `NtfsSparseFile.cs` | Two threads creating the same file could zero blocks that had just been written, leaving silent holes in a "finished" file |
| `DownloadMode.cs` | Connected peers were dropped on the next tick if their *re*connect delay had not passed, so any peer that had ever disconnected was useless for a while |
| `TorrentManager.cs` | Peers that supplied a magnet's metadata had to wait 10 seconds before being used for the download |
| `Utp/UtpPeerConnection.cs`, `UtpConnectionListener.cs` | Closing a uTP connection told the other side nothing, so it refused to be reconnected to until its timeout |
| `MonoTorrent.Client/.../TrackerTier.cs` | Seed and peer counts sent with an announce were parsed and then ignored, so a tracker without scrape support showed none |
| `BEncodeDecoder.*.cs` | Lists and dictionaries could be nested without a limit, which ended the process. The limit is 256, as in `BEncodeReader` |
| `PathValidator.cs`, `Torrent.cs`, `TorrentManager.cs`, `DiskManager.cs` | File names were only checked in some torrent formats and not for every kind of path. All are checked now, and the resulting path has to be inside the torrent's folder |
| `MetadataMode.cs` | Metadata that matched the magnet link but could not be used was downloaded again without end. It is an error now |
| `MetadataMode.cs` | A peer's claim about the size of a magnet's metadata was reserved in memory without a limit. The limit is 32 MiB |
| `HTTPTrackerConnection.cs` | Responses were read without a limit. The limit is 4 MiB after decompression |
| `AnnouncedPeers.cs` (new), `MessageLoop.cs`, `DhtEngine.cs` | Peers announced over DHT were kept for good, once for every announce. They expire after 45 minutes, and there is a limit |
