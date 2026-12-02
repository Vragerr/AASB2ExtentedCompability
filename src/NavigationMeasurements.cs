using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Verse;

namespace AASB2ExtendedCompatibility
{
    internal static class NavigationMeasurements
    {
        internal enum Step
        {
            StartPath, FindCrossFloorWork, ExtendReach, Plan, NativeCost,
            DoorAccess, NativePermission, CandidateIteration, CandidateSource, NativeSelection,
            Validator, NativeReach, NativeStairs, NativePathfinder
        }

        internal enum Event
        {
            StairCostReachRejected, StairCostMemoHit, WalkCostMemoHit, WorkReachMemoHit, WorkPermissionMemoHit
        }

        private const int RootCount = 3;
        private static readonly Step[] steps = Enum.GetValues<Step>();
        private static readonly Event[] events = Enum.GetValues<Event>();
        private static volatile Session active;
        internal static bool Active => active != null;

        internal static void Start(int tick, int frame) => active = new Session(tick, frame);

        internal static string Stop(int tick, int frame)
        {
            var session = active;
            active = null;
            return session?.Report(tick, frame);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Scope Enter(Step step)
        {
            var session = active;
            if (session == null || !UnityData.IsInMainThread ||
                (session.Depth == 0 && (int)step >= RootCount))
                return default;
            return new Scope(session, step);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void Record(Event item)
        {
            var session = active;
            if (session != null && UnityData.IsInMainThread && session.Depth > 0)
                session.Events[session.Root, (int)item]++;
        }

        internal readonly struct Scope : IDisposable
        {
            private readonly Session session;
            private readonly Step step;
            private readonly long started, previousChildren;

            internal Scope(Session session, Step step)
            {
                this.session = session;
                this.step = step;
                if (session.Depth++ == 0)
                    session.Root = (int)step;
                previousChildren = session.Children;
                session.Children = 0;
                started = Stopwatch.GetTimestamp();
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public void Dispose()
            {
                if (session == null)
                    return;
                session.Close(step, started, previousChildren);
            }
        }

        internal struct Stats
        {
            internal long Calls, Total, Self, Max;
            internal void Add(long total, long self)
            {
                Calls++;
                Total += total;
                Self += self;
                Max = Math.Max(Max, total);
            }
        }

        internal sealed class Session
        {
            private readonly int startedTick, startedFrame;
            private readonly long started = Stopwatch.GetTimestamp();
            internal readonly Stats[,] Rows = new Stats[RootCount, steps.Length];
            internal readonly Stats[] Roots = new Stats[RootCount];
            internal readonly long[,] Events = new long[RootCount, events.Length];
            internal int Depth, Root;
            internal long Children;

            internal void Close(Step step, long start, long previousChildren)
            {
                long total = Stopwatch.GetTimestamp() - start;
                long self = total - Children;
                Rows[Root, (int)step].Add(total, self);
                if (--Depth == 0)
                {
                    Roots[Root].Add(total, self);
                    Children = 0;
                }
                else
                    Children = previousChildren + total;
            }

            internal Session(int tick, int frame)
            {
                startedTick = tick;
                startedFrame = frame;
            }

            internal string Report(int tick, int frame)
            {
                int ticks = tick - startedTick, frames = frame - startedFrame;
                double seconds = (Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency;
                double ms = 1000d / Stopwatch.Frequency;
                var text = new StringBuilder("Skiptech navigation timings (main thread, nested instrumentation enabled)")
                    .AppendLine().Append("seconds=").Append(seconds.ToString("F3"))
                    .Append(" frames=").Append(frames).Append(" ticks=").Append(ticks)
                    .Append(" FPS=").Append((frames / seconds).ToString("F1"))
                    .Append(" TPS=").Append((ticks / seconds).ToString("F1"));
                long sum = 0, delegatedSum = 0;
                for (int root = 0; root < RootCount; root++)
                {
                    if (Roots[root].Calls == 0)
                        continue;
                    long external = 0;
                    text.AppendLine().Append("Root ").Append(steps[root]).Append(" calls=").Append(Roots[root].Calls)
                        .Append(" inclusive ms=").Append((Roots[root].Total * ms).ToString("F3"))
                        .Append(" peak ms/call=").Append((Roots[root].Max * ms).ToString("F3"));
                    for (int i = 0; i < steps.Length; i++)
                    {
                        var row = Rows[root, i];
                        if (row.Calls == 0)
                            continue;
                        bool delegated = steps[i] is Step.NativePermission or Step.NativeSelection or Step.CandidateSource or Step.Validator or
                            Step.NativeReach or Step.NativeStairs or Step.NativePathfinder;
                        if (delegated)
                            external += row.Self;
                        text.AppendLine().Append("  ").Append(steps[i]).Append(" calls=").Append(row.Calls)
                            .Append(" inclusive ms=").Append((row.Total * ms).ToString("F3"))
                            .Append(" self ms=").Append((row.Self * ms).ToString("F3"));
                    }
                    for (int i = 0; i < events.Length; i++)
                        if (Events[root, i] != 0)
                            text.AppendLine().Append("  ").Append(events[i]).Append(" count=").Append(Events[root, i]);
                    sum += Roots[root].Total;
                    delegatedSum += external;
                    text.AppendLine().Append("  delegated self ms=").Append((external * ms).ToString("F3"))
                        .Append(" remaining self ms=").Append(((Roots[root].Total - external) * ms).ToString("F3"));
                }
                text.AppendLine().Append("Inclusive total ms=").Append((sum * ms).ToString("F3"))
                    .Append(" delegated self ms=").Append((delegatedSum * ms).ToString("F3"))
                    .Append(" remaining self ms=").Append(((sum - delegatedSum) * ms).ToString("F3"));
                if (frames > 0)
                    text.Append(" inclusive ms/frame=").Append((sum * ms / frames).ToString("F5"));
                if (ticks > 0)
                    text.Append(" inclusive ms/tick=").Append((sum * ms / ticks).ToString("F5"));
                return text.ToString();
            }
        }
    }
}
