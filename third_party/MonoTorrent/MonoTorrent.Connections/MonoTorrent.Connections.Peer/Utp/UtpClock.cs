using System.Diagnostics;

namespace MonoTorrent.Connections.Peer.Utp
{
    interface IUtpClock
    {
        uint Microseconds { get; }
    }

    sealed class StopwatchUtpClock : IUtpClock
    {
        public static StopwatchUtpClock Instance { get; } = new ();

        StopwatchUtpClock ()
        {
        }

        public uint Microseconds {
            get {
                ulong ticks = (ulong) Stopwatch.GetTimestamp ();
                ulong frequency = (ulong) Stopwatch.Frequency;
                // Split so the product cannot overflow, which it did after about 21 days of uptime.
                ulong microseconds = ticks / frequency * 1_000_000UL + ticks % frequency * 1_000_000UL / frequency;
                return unchecked((uint) microseconds);
            }
        }
    }
}
