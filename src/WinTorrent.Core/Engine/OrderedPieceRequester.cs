using MonoTorrent;
using MonoTorrent.PiecePicking;

namespace WinTorrent.Core.Engine;

/// <summary>Adds "in order" and "first and last pieces first" to the engine's standard piece selection.</summary>
sealed class OrderedPieceRequester(bool sequential, bool edgesFirst) : IPieceRequester
{
    const long EdgeBytes = 4 << 20;
    readonly StandardPieceRequester inner = new(new PieceRequesterSettings(allowRandomised: !sequential, allowRarestFirst: !sequential));
    bool hasEdges;
    BitField edges, masked;

    public bool InEndgameMode => inner.InEndgameMode;

    public void Initialise(IPieceRequesterData data, IMessageEnqueuer enqueuer, ReadOnlySpan<ReadOnlyBitField> ignorable)
    {
        inner.Initialise(data, enqueuer, ignorable);
        if (!edgesFirst)
            return;
        hasEdges = true;
        edges = new BitField(data.PieceCount);
        masked = new BitField(data.PieceCount);
        foreach (var file in data.Files.Where(f => f.Length > 0))
        {
            // Players look for an index near either end, which can be larger than one small piece.
            var count = (int)Math.Clamp(Math.Min(EdgeBytes, file.Length / 50) / data.PieceLength + 1, 1, file.PieceCount);
            for (var i = 0; i < count; i++)
            {
                edges[file.StartPieceIndex + i] = true;
                edges[file.EndPieceIndex - i] = true;
            }
        }
    }

    public void AddRequests(ReadOnlySpan<(IRequester Peer, ReadOnlyBitField Available)> peers)
    {
        if (!hasEdges)
        {
            inner.AddRequests(peers);
            return;
        }
        var available = new ReadOnlyBitField[peers.Length];
        for (var i = 0; i < peers.Length; i++)
            available[i] = peers[i].Available;
        foreach (var (peer, bits) in peers)
            if (peer.SuggestedPieces.Count > 0 || (!peer.IsChoking && peer.AmRequestingPiecesCount == 0))
                AddRequests(peer, bits, available);
    }

    public void AddRequests(IRequester peer, ReadOnlyBitField available, ReadOnlySpan<ReadOnlyBitField> peers)
    {
        if (hasEdges && !peer.IsChoking)
        {
            masked.From(available);
            masked.And(edges);
            if (!masked.AllFalse)
                inner.AddRequests(peer, masked, peers);
        }
        inner.AddRequests(peer, available, peers);
    }

    public bool ValidatePiece(IRequester peer, PieceSegment segment, out bool complete, HashSet<IRequester> involved)
        => inner.ValidatePiece(peer, segment, out complete, involved);
    public bool IsInteresting(IRequester peer, ReadOnlyBitField bits) => inner.IsInteresting(peer, bits);
    public void CancelRequests(IRequester peer, int start, int end) => inner.CancelRequests(peer, start, end);
    public void RequestRejected(IRequester peer, PieceSegment request) => inner.RequestRejected(peer, request);
    public int CurrentRequestCount() => inner.CurrentRequestCount();
}
