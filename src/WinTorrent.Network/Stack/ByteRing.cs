namespace WinTorrent.Network.Stack;

/// <summary>A growable circular byte queue that also allows reads at an offset, for retransmission.</summary>
sealed class ByteRing(int capacity)
{
    byte[] data = [];
    int head;

    public int Count { get; private set; }
    public int Capacity { get; } = capacity;
    public int Free => Capacity - Count;

    public void Write(ReadOnlySpan<byte> source)
    {
        if (source.Length > Free)
            throw new InvalidOperationException("Ring overflow.");
        if (Count + source.Length > data.Length)
            Grow(Count + source.Length);
        var tail = (head + Count) % data.Length;
        var first = Math.Min(source.Length, data.Length - tail);
        source[..first].CopyTo(data.AsSpan(tail));
        source[first..].CopyTo(data);
        Count += source.Length;
    }

    public void Peek(int offset, Span<byte> destination)
    {
        if (destination.IsEmpty)
            return;
        var start = (head + offset) % data.Length;
        var first = Math.Min(destination.Length, data.Length - start);
        data.AsSpan(start, first).CopyTo(destination);
        data.AsSpan(0, destination.Length - first).CopyTo(destination[first..]);
    }

    public void Discard(int count)
    {
        if (count == 0)
            return;
        Count -= count;
        head = Count == 0 ? 0 : (head + count) % data.Length;
    }

    public int Read(Span<byte> destination)
    {
        var count = Math.Min(destination.Length, Count);
        Peek(0, destination[..count]);
        Discard(count);
        return count;
    }

    void Grow(int needed)
    {
        var bigger = new byte[Math.Min(Capacity, Math.Max(needed, Math.Max(16384, data.Length * 2)))];
        Peek(0, bigger.AsSpan(0, Count));
        data = bigger;
        head = 0;
    }
}
