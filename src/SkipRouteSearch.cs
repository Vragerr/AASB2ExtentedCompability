using System;
using System.Buffers;
using System.Collections.Generic;

namespace AASB2ExtendedCompatibility
{
    internal static class SkipRouteSearch
    {
        internal readonly record struct Edge(int Entry, int Exit);
        internal readonly record struct Route(Edge First, float Cost, IReadOnlyList<Edge> Steps);

        internal static Route? Find(int count, Func<int, int> band, Func<int, bool> canEnter,
            Func<int, bool> canExit, Func<int, int, float> walk, Func<int, float> finish, Func<int, int, bool> canJump, float jumpCost, bool allowStairs = false, bool captureSteps = true, int? reachGoalBand = null,
            Func<int, int, float, float, float> boundedWalk = null, Func<int, float, float, float> boundedFinish = null)
        {
            if (count < 2 || !float.IsFinite(jumpCost) || jumpCost <= 0)
                return null;
            int nodes = checked(2 * count);
            var best = ArrayPool<float>.Shared.Rent(reachGoalBand.HasValue ? checked(nodes + count) : nodes);
            var previous = ArrayPool<int>.Shared.Rent(nodes);
            var closed = ArrayPool<bool>.Shared.Rent(nodes);
            try
            {
                return FindCore(count, band, canEnter, canExit, walk, finish, canJump, jumpCost, allowStairs,
                    best, previous, closed, nodes, captureSteps, reachGoalBand, boundedWalk, boundedFinish);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(best);
                ArrayPool<int>.Shared.Return(previous);
                ArrayPool<bool>.Shared.Return(closed);
            }
        }

        private static Route? FindCore(int count, Func<int, int> band, Func<int, bool> canEnter,
            Func<int, bool> canExit, Func<int, int, float> walk, Func<int, float> finish, Func<int, int, bool> canJump,
            float jumpCost, bool allowStairs, float[] best, int[] previous, bool[] closed, int nodes, bool captureSteps, int? reachGoalBand,
            Func<int, int, float, float, float> boundedWalk, Func<int, float, float, float> boundedFinish)
        {
            Array.Fill(previous, -1, 0, nodes);
            Array.Clear(closed, 0, nodes);
            Array.Fill(best, float.PositiveInfinity, 0, nodes);
            if (reachGoalBand.HasValue)
                Array.Fill(best, float.NaN, nodes, count);
            int firstExit = -1;
            bool multipleExitBands = false;
            for (int door = 0; door < count; door++)
                if (canExit(door))
                {
                    if (firstExit < 0)
                        firstExit = door;
                    else if (band(door) != band(firstExit))
                    {
                        multipleExitBands = true;
                        break;
                    }
                }
            if (firstExit < 0)
                return null;

            for (int door = 0; door < count; door++)
            {
                // A boarding state can only leave by jumping. Discard dead ends
                // before paying for native walk or stair queries to those doors.
                int boardingNode = 2 * door + 1;
                if (!canEnter(door) || !HasExit(door))
                    closed[boardingNode] = true;
                else
                {
                    float approach = walk(-1, door);
                    best[boardingNode] = approach;
                    // CanReach only needs one executable route. Test goal-floor
                    // exits before paying for the remaining starting legs.
                    if (reachGoalBand is int goalBand && float.IsFinite(approach + jumpCost) && band(door) != goalBand)
                        for (int exit = 0; exit < count; exit++)
                        {
                            if (band(exit) != goalBand || !canExit(exit) || canJump?.Invoke(door, exit) == false)
                                continue;
                            float total = (approach + jumpCost) + FinishCost(exit);
                            if (float.IsFinite(total))
                            {
                                var edge = new Edge(door, exit);
                                return new Route(edge, total, captureSteps ? new[] { edge } : null);
                            }
                        }
                }
            }

            float FinishCost(int exit)
            {
                if (!reachGoalBand.HasValue)
                    return finish(exit);
                ref float recorded = ref best[nodes + exit];
                if (float.IsNaN(recorded))
                    recorded = finish(exit);
                return recorded;
            }

            bool HasExit(int from)
            {
                int sourceBand = band(from);
                if (!multipleExitBands && band(firstExit) == sourceBand)
                    return false;
                if (canJump == null)
                    return true;
                for (int to = 0; to < count; to++)
                    if (sourceBand != band(to) && canExit(to) && canJump(from, to))
                        return true;
                return false;
            }

            int last = -1;
            float totalCost = float.PositiveInfinity;
            for (;;)
            {
                int current = -1;
                float cost = totalCost;
                for (int node = 0; node < nodes; node++)
                    if (!closed[node] && best[node] < cost)
                    {
                        current = node;
                        cost = best[node];
                    }
                if (current == -1)
                    break;

                closed[current] = true;
                int from = current / 2;
                bool boarding = (current & 1) == 1;
                if (!boarding)
                {
                    float total = cost + (reachGoalBand.HasValue || boundedFinish == null
                        ? FinishCost(from) : boundedFinish(from, cost, totalCost));
                    if (total < totalCost)
                    {
                        last = current;
                        totalCost = total;
                        if (reachGoalBand.HasValue)
                            break;
                    }
                }

                // Walking and jump costs are nonnegative. An edge cannot improve a
                // node or the completed route if its prefix already costs as much.
                float minimumNextCost = boarding ? cost + jumpCost : cost;
                if (minimumNextCost >= totalCost)
                    continue;
                int sourceBand = band(from);
                for (int to = 0; to < count; to++)
                {
                    bool same = sourceBand == band(to);
                    int next = 2 * to + (boarding ? 0 : 1);
                    if (closed[next] || minimumNextCost >= best[next] || (boarding ? same || !canExit(to) || canJump?.Invoke(from, to) == false : (!same && !allowStairs)))
                        continue;
                    float candidate = boarding ? minimumNextCost : cost +
                        (same || reachGoalBand.HasValue || boundedWalk == null
                            ? walk(from, to) : boundedWalk(from, to, cost, Math.Min(best[next], totalCost)));
                    if (candidate >= best[next] || candidate >= totalCost)
                        continue;
                    best[next] = candidate;
                    previous[next] = current;
                }
            }
            if (last < 0)
                return null;
            List<Edge> steps = captureSteps ? new List<Edge>() : null;
            Edge first = default;
            for (int node = last; previous[node] >= 0; node = previous[node])
                if ((node & 1) == 0)
                {
                    first = new Edge(previous[node] / 2, node / 2);
                    steps?.Add(first);
                }
            steps?.Reverse();
            return new Route(first, totalCost, steps);
        }
    }
}
