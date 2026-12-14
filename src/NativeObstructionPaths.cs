using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace AASB2ExtendedCompatibility;

internal static class NativeObstructionPaths
{
    private static readonly Type[] PathArguments =
    {
        typeof(IntVec3), typeof(LocalTargetInfo), typeof(TraverseParms), typeof(PathFinderCostTuning?),
        typeof(PathEndMode), typeof(PathRequest.IPathGridCustomizer)
    };

    private static readonly AccessTools.FieldRef<FloodFiller, Map> FloodMap = AccessTools.FieldRefAccess<FloodFiller, Map>("map");
    private static readonly AccessTools.FieldRef<FloodFiller, Queue<IntVec3>> Open = AccessTools.FieldRefAccess<FloodFiller, Queue<IntVec3>>("openSet");
    private static readonly AccessTools.FieldRef<FloodFiller, List<int>> Visited = AccessTools.FieldRefAccess<FloodFiller, List<int>>("visited");
    private static readonly AccessTools.FieldRef<FloodFiller, IntGrid> Distance = AccessTools.FieldRefAccess<FloodFiller, IntGrid>("traversalDistance");

    internal static void Install()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".obstruction-path");
        try
        {
            foreach (var type in new[] { typeof(JobGiver_AISapper), typeof(JobGiver_ExitMap) })
                harmony.Patch(AccessTools.DeclaredMethod(type, "TryGiveJob"),
                    transpiler: new HarmonyMethod(typeof(NativeObstructionPaths), nameof(UseNativeSegments)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Reachability), "CheckCellBasedReachability"),
                transpiler: new HarmonyMethod(typeof(NativeObstructionPaths), nameof(UseLinkedFlood)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Obstruction paths", "native destructive search", error);
        }
    }

    private static IEnumerable<CodeInstruction> UseNativeSegments(IEnumerable<CodeInstruction> code) =>
        NativePatchContract.ReplaceCall(code, typeof(NativeObstructionPaths),
            AccessTools.DeclaredMethod(typeof(PathFinder), nameof(PathFinder.FindPathNow), PathArguments), nameof(FindBlockerSegment));

    private static bool CrossesFloors(Pawn pawn, IntVec3 origin, LocalTargetInfo target, Map map) =>
        pawn?.Spawned == true && pawn.Map == map && origin == pawn.Position && target.IsValid &&
        ABBands.CompOf(map) is { Banded: true } bands && origin.InBounds(map) && target.Cell.InBounds(map) &&
        !bands.InGutter(origin) && !bands.InGutter(target.Cell) && bands.BandOf(origin) != bands.BandOf(target.Cell);

    private static IEnumerable<CodeInstruction> UseLinkedFlood(IEnumerable<CodeInstruction> code) =>
        NativePatchContract.ReplaceCall(code, typeof(NativeObstructionPaths),
            AccessTools.DeclaredMethod(typeof(FloodFiller), nameof(FloodFiller.FloodFill),
                new[] { typeof(IntVec3), typeof(Predicate<IntVec3>), typeof(Func<IntVec3, bool>), typeof(int), typeof(bool), typeof(IEnumerable<IntVec3>) }),
            nameof(FloodAcrossStairs), new CodeInstruction(OpCodes.Ldarg_S, (byte)4));

    private static void FloodAcrossStairs(FloodFiller flood, IntVec3 root, Predicate<IntVec3> pass,
        Func<IntVec3, bool> visit, int max, bool rememberParents, IEnumerable<IntVec3> extraRoots, TraverseParms traversal)
    {
        var map = FloodMap(flood);
        var pawn = traversal.pawn;
        if (traversal.mode != TraverseMode.PassAllDestroyableThings || rememberParents ||
            ABMod.Settings?.crossLevelTravel != true || pawn?.Map != map ||
            ABBands.CompOf(map) is not { Banded: true } bands)
        {
            flood.FloodFill(root, pass, visit, max, rememberParents, extraRoots);
            return;
        }

        var pairs = new List<KeyValuePair<Building_Door, Building_Door>>();
        ABWormhole.CollectPairs(map, pairs);
        var links = new Dictionary<IntVec3, List<IntVec3>>();
        foreach (var pair in pairs)
        {
            if (pair.Key.IsForbidden(pawn) || pair.Value.IsForbidden(pawn))
                continue;
            var a = Mouth(pair.Key);
            var b = Mouth(pair.Value);
            if (!a.InBounds(map) || !b.InBounds(map) || bands.InGutter(a) || bands.InGutter(b) ||
                bands.BandOf(a) == bands.BandOf(b))
                continue;
            Add(a, b);
            Add(b, a);
        }

        void Add(IntVec3 a, IntVec3 b)
        {
            if (!links.TryGetValue(a, out var destinations))
                links.Add(a, destinations = new List<IntVec3>());
            destinations.Add(b);
        }

        flood.FloodFill(root, (cell) => !bands.InGutter(cell) && pass(cell), (cell, distance) =>
        {
            if (visit(cell))
                return true;
            if (links.TryGetValue(cell, out var destinations))
                foreach (var next in destinations)
                {
                    int index = map.cellIndices.CellToIndex(next);
                    if (Distance(flood)[index] != -1 || !pass(next))
                        continue;
                    Distance(flood)[index] = distance + 1;
                    Visited(flood).Add(index);
                    Open(flood).Enqueue(next);
                }
            return false;
        }, max, false, extraRoots);
    }

    private static IntVec3 Mouth(Building_Door door) =>
        ABLinkApproach.TryGet(door, out var link) ? link.mouth : door.Position;

        private static PawnPath FindBlockerSegment(PathFinder finder, IntVec3 start, LocalTargetInfo target,
        TraverseParms traversal, PathFinderCostTuning? tuning, PathEndMode endMode, PathRequest.IPathGridCustomizer customizer)
    {
        var pawn = traversal.pawn;
        var map = pawn?.Map;
        if (traversal.mode != TraverseMode.PassAllDestroyableThings || !CrossesFloors(pawn, start, target, map))
            return finder.FindPathNow(start, target, traversal, tuning, endMode, customizer);

        if (ABMod.Settings?.crossLevelTravel != true || customizer != null)
            return PawnPath.NotFound;

        var bands = ABBands.CompOf(map);
        int from = bands.BandOf(start);
        int to = bands.BandOf(target.Cell);
        var links = new List<KeyValuePair<Building_Door, Building_Door>>();
        ABWormhole.CollectPairs(map, links);
        PawnPath best = null;
        float bestCost = float.MaxValue;
        foreach (var pair in links)
        {
            var near = pair.Key;
            var far = pair.Value;
            if (bands.BandOf(near.Position) != from)
                (near, far) = (far, near);
            if (bands.BandOf(near.Position) != from || bands.BandOf(far.Position) != to ||
                near.IsForbidden(pawn) || far.IsForbidden(pawn))
                continue;
            var entry = Mouth(near);
            var exit = Mouth(far);
            if (!entry.InBounds(map) || !exit.InBounds(map) || !entry.Walkable(map) || !exit.Walkable(map) ||
                bands.BandOf(entry) != from || bands.BandOf(exit) != to)
                continue;

            var approach = finder.FindPathNow(start, entry, traversal, tuning, PathEndMode.OnCell);
            if (!approach.Found)
            {
                approach.Dispose();
                continue;
            }
            var landing = finder.FindPathNow(exit, target, traversal, tuning, endMode);
            var cost = approach.TotalCost + landing.TotalCost;
            if (!landing.Found || cost >= bestCost)
            {
                approach.Dispose();
                landing.Dispose();
                continue;
            }

            // Only the two stock job givers consume this path, as a blocker query.
            // Their normal path follower still uses the original AASB2 transitions.
            bool blockedBeforeLink = approach.FirstBlockingBuilding(out _, pawn) != null;
            best?.Dispose();
            best = blockedBeforeLink ? approach : landing;
            (blockedBeforeLink ? landing : approach).Dispose();
            bestCost = cost;
        }
        return best ?? PawnPath.NotFound;
    }
}
