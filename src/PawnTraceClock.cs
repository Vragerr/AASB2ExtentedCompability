using System;
using System.Diagnostics;

namespace AASB2ExtendedCompatibility
{
    internal sealed class PawnTraceClock
    {
        private long lastTime;
        private bool wasPaused;
        internal int StartTick { get; }
        internal int LastTick { get; private set; }
        internal int Ticks { get; private set; }
        internal double Seconds { get; private set; }

        internal PawnTraceClock(long timestamp, bool paused, int tick)
        {
            lastTime = timestamp;
            wasPaused = paused;
            StartTick = LastTick = tick;
        }

        internal void Sample(long timestamp, bool paused, int tick)
        {
            // The interval belongs to the previous Root.Update state.
            if (!wasPaused)
                Seconds += Math.Max(0, timestamp - lastTime) / (double)Stopwatch.Frequency;
            Ticks += Math.Max(0, tick - LastTick);
            lastTime = timestamp;
            LastTick = tick;
            wasPaused = paused;
        }
    }
}
