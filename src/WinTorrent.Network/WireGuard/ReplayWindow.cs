namespace WinTorrent.Network.WireGuard;

/// <summary>Accepts each transport counter at most once, tolerating reordering within a sliding window.</summary>
sealed class ReplayWindow
{
    const int Words = 128;
    const ulong Size = Words * 64;
    readonly ulong[] bits = new ulong[Words];
    ulong highest;

    public bool TryAccept(ulong counter)
    {
        if (counter > highest)
        {
            var from = highest / 64;
            var steps = Math.Min(counter / 64 - from, Words);
            for (ulong i = 1; i <= steps; i++)
                bits[(from + i) % Words] = 0;
            highest = counter;
        }
        // One word is always partly recycled, so the usable window is a word short of the storage.
        else if (highest - counter >= Size - 64)
        {
            return false;
        }

        ref var word = ref bits[counter / 64 % Words];
        var mask = 1UL << (int)(counter % 64);
        if ((word & mask) != 0)
            return false;
        word |= mask;
        return true;
    }
}
