using System;
using System.Collections.Generic;
using System.Linq;

namespace MonoTorrent.Dht
{
    /// <summary>
    /// The peers other nodes have announced to this one. Anyone can announce anything, so the number of
    /// torrents and peers is limited, and every entry expires unless it is announced again.
    /// </summary>
    class AnnouncedPeers
    {
        internal const int MaxTorrents = 2000;
        internal const int MaxPeersPerTorrent = 100;

        /// <summary>Clients announce every 15 to 30 minutes.</summary>
        internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes (45);

        readonly Dictionary<NodeId, Dictionary<CompactEndPoint, (Node Node, TimeSpan Added)>> torrents = new ();

        public int Count => torrents.Count;

        public void Add (NodeId infoHash, Node node, TimeSpan now)
        {
            if (!torrents.TryGetValue (infoHash, out var peers)) {
                if (torrents.Count >= MaxTorrents)
                    return;
                torrents.Add (infoHash, peers = new Dictionary<CompactEndPoint, (Node, TimeSpan)> ());
            }

            if (peers.Count >= MaxPeersPerTorrent && !peers.ContainsKey (node.EndPoint))
                peers.Remove (peers.MinBy (t => t.Value.Added).Key);
            peers[node.EndPoint] = (node, now);
        }

        public IReadOnlyList<Node> Get (NodeId infoHash, TimeSpan now)
            => torrents.TryGetValue (infoHash, out var peers)
                ? peers.Values.Where (t => now - t.Added < Lifetime).Select (t => t.Node).ToArray ()
                : Array.Empty<Node> ();

        public void RemoveExpired (TimeSpan now)
        {
            foreach (var (infoHash, peers) in torrents.ToArray ()) {
                foreach (var (endPoint, peer) in peers.ToArray ())
                    if (now - peer.Added >= Lifetime)
                        peers.Remove (endPoint);
                if (peers.Count == 0)
                    torrents.Remove (infoHash);
            }
        }
    }
}
