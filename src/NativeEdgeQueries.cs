using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace AASB2ExtendedCompatibility;

// The installed AASB2 picker already chooses the entry band and supplies its
// validators. Its nested lookup must not reapply the unconditional surface filter.
internal static class NativeEdgeQueries
{
    [ThreadStatic] private static Map originalEdgeSearch;
    [ThreadStatic] private static CellRect logicalEdge;
    private static Func<CellRect, Rot4?, IntVec3> edgeOf;
    private static AccessTools.FieldRef<List<IntVec3>> edgeCache;
    private static AccessTools.FieldRef<IntVec3> edgeCacheSize;
    private static readonly ConditionalWeakTable<int[], object> corrected = new();

    internal static void Install()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".edge-query-context");
        try
        {
            var arrivals = AccessTools.TypeByName("AsAboveSoBelow.Patch_RCellFinder_ABBandArrival");
            var branch = AccessTools.DeclaredMethod(arrivals, "Prefix");
            var helper = AccessTools.DeclaredMethod(typeof(ABBandEdges), nameof(ABBandEdges.NeedsRedirect));
            var random = AccessTools.DeclaredMethod(typeof(CellFinder), nameof(CellFinder.TryFindRandomEdgeCellWith),
                new[] { typeof(Predicate<IntVec3>), typeof(Map), typeof(float), typeof(IntVec3).MakeByRefType() });
            NativePatchContract.RequireCalls(branch, random, 1, "AASB2 selected-band lookup");
            HarmonyMethod Hook(string name) => new(typeof(NativeEdgeQueries), name);
            var capacity = AccessTools.DeclaredMethod(typeof(ABBandArrivals), "EdgeCellsPerBand");
            var roll = AccessTools.DeclaredMethod(typeof(CellFinder), nameof(CellFinder.RandomEdgeCell), new[] { typeof(Map) });
            edgeOf = AccessTools.DeclaredMethod(AccessTools.TypeByName("AsAboveSoBelow.ABBandSafety"), "EdgeOf")
                .CreateDelegate<Func<CellRect, Rot4?, IntVec3>>();
            edgeCache = AccessTools.StaticFieldRefAccess<List<IntVec3>>(AccessTools.DeclaredField(typeof(CellFinder), "mapEdgeCells"));
            edgeCacheSize = AccessTools.StaticFieldRefAccess<IntVec3>(AccessTools.DeclaredField(typeof(CellFinder), "mapEdgeCellsSize"));
            NativePatchContract.RequireCalls(random, roll, 1, "Native edge roll");
            harmony.Patch(capacity, postfix: Hook(nameof(CountLogicalEdges)));
            harmony.Patch(roll, prefix: Hook(nameof(RollLogicalEdge)));
            harmony.Patch(branch, transpiler: Hook(nameof(KeepSelectedBand)));
            harmony.Patch(helper, postfix: Hook(nameof(KeepLookupContext)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Map edges", "AASB2 selected-band lookup", error);
        }
        InstallExitRecovery();
        InstallColonyBoundary();
        InstallExitArrival();
    }

    private static void CountLogicalEdges(Map map, ABBandMap bands, int[] __result)
    {
        if (bands?.Banded != true || __result == null || !corrected.TryAdd(__result, new object()))
            return;
        for (int floor = 0; floor < __result.Length; floor++)
            __result[floor] = bands.RectOfBand(floor).EdgeCells.Count(cell => cell.InBounds(map) &&
                !bands.InGutter(cell) && cell.Standable(map) && !map.fogGrid.IsFogged(cell));
    }

    private static IEnumerable<CodeInstruction> KeepSelectedBand(IEnumerable<CodeInstruction> instructions)
    {
        var body = instructions.ToList();
        var random = AccessTools.DeclaredMethod(typeof(CellFinder), nameof(CellFinder.TryFindRandomEdgeCellWith),
            new[] { typeof(Predicate<IntVec3>), typeof(Map), typeof(float), typeof(IntVec3).MakeByRefType() });
        var chosen = body.Select(op => op.operand).OfType<FieldInfo>().Distinct().Single(field => field.Name == "chosen");
        int read = body.FindIndex(op => op.LoadsField(chosen));
        NativePatchContract.Require(random, read > 0 && body[read - 1].IsLdloc(), "Chosen floor field");
        NativePatchContract.Replace(body, body.Single(op => op.Calls(random)),
            AccessTools.DeclaredMethod(typeof(NativeEdgeQueries), nameof(SearchLogicalEdge)),
            new CodeInstruction(body[read - 1].opcode, body[read - 1].operand),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ldfld, chosen));
        return body;
    }

    private static bool SearchLogicalEdge(Predicate<IntVec3> validator, Map map, float roadChance, out IntVec3 result, int chosen)
    {
        var previousMap = originalEdgeSearch;
        var previousRect = logicalEdge;
        var previousCells = edgeCache();
        var previousSize = edgeCacheSize();
        originalEdgeSearch = map;
        logicalEdge = ABBands.CompOf(map).RectOfBand(chosen);
        edgeCache() = logicalEdge.EdgeCells.ToList();
        edgeCacheSize() = map.Size;
        try { return CellFinder.TryFindRandomEdgeCellWith(validator, map, roadChance, out result); }
        finally
        {
            edgeCacheSize() = previousSize;
            edgeCache() = previousCells;
            logicalEdge = previousRect;
            originalEdgeSearch = previousMap;
        }
    }

    internal static bool IsSelectedEntryEdge(Map map, IntVec3 cell) =>
        map != null && map == originalEdgeSearch && logicalEdge.IsOnEdge(cell);

    private static bool RollLogicalEdge(Map map, ref IntVec3 __result)
    {
        if (map != originalEdgeSearch || map == null)
            return true;
        __result = edgeOf(logicalEdge, null);
        return false;
    }

    private static void KeepLookupContext(Map map, ref bool __result)
    {
        if (map != null && map == originalEdgeSearch)
            __result = false;
    }

    [ThreadStatic] private static HashSet<District> logicalDistricts;

    private static void InstallColonyBoundary()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".colony-edge-context");
        try
        {
            var search = AccessTools.DeclaredMethod(typeof(RCellFinder), nameof(RCellFinder.TryFindRandomSpotJustOutsideColony),
                new[] { typeof(IntVec3), typeof(Map), typeof(Pawn), typeof(IntVec3).MakeByRefType(), typeof(Predicate<IntVec3>) });
            var getter = AccessTools.PropertyGetter(typeof(District), nameof(District.TouchesMapEdge));
            var validator = PatchProcessor.GetOriginalInstructions(search).Select(op => op.operand).OfType<MethodInfo>()
                .Distinct().Single(method => method.DeclaringType?.DeclaringType == typeof(RCellFinder) &&
                    method.ReturnType == typeof(bool) && method.GetMethodBody() != null &&
                    PatchProcessor.GetOriginalInstructions(method).Any(op => op.Calls(getter)));
            HarmonyMethod Hook(string name) => new(typeof(NativeEdgeQueries), name);
            harmony.Patch(validator, transpiler: Hook(nameof(LogicalDistrictTest)));
            harmony.Patch(search, prefix: Hook(nameof(BeginColonySearch)), finalizer: Hook(nameof(EndColonySearch)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Map edges", "outdoor colony district", error);
        }
    }

    private static void BeginColonySearch(Map map, out HashSet<District> __state)
    {
        __state = logicalDistricts;
        logicalDistricts = null;
        if (ABBands.CompOf(map) is not { Banded: true } bands)
            return;
        var districts = new HashSet<District>();
        for (int floor = 0; floor < bands.bandCount; floor++)
            foreach (var cell in bands.RectOfBand(floor).EdgeCells)
                if (cell.InBounds(map) && cell.Standable(map) && cell.GetDistrict(map) is { } district)
                    districts.Add(district);
        logicalDistricts = districts;
    }

    private static void EndColonySearch(HashSet<District> __state) => logicalDistricts = __state;

    private static IEnumerable<CodeInstruction> LogicalDistrictTest(IEnumerable<CodeInstruction> code) =>
        NativePatchContract.ReplaceCall(code, typeof(NativeEdgeQueries), AccessTools.PropertyGetter(typeof(District),
            nameof(District.TouchesMapEdge)), nameof(DistrictTouchesEdge));

    private static bool DistrictTouchesEdge(District district) => district.TouchesMapEdge || logicalDistricts?.Contains(district) == true;

    private static Action<Map, ABBandMap, Pawn> nativeSeamExit;

    private static void InstallExitArrival()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".surface-exit-arrival");
        try
        {
            var helper = AccessTools.DeclaredMethod(typeof(ABBandLeaverExit), "TryExit");
            nativeSeamExit = helper.CreateDelegate<Action<Map, ABBandMap, Pawn>>();
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Pawn_PathFollower), "PatherArrived"),
                transpiler: new HarmonyMethod(typeof(NativeEdgeQueries), nameof(CompleteLogicalExit)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Map edges", "arrived at native seam", error);
        }
    }

    private static IEnumerable<CodeInstruction> CompleteLogicalExit(IEnumerable<CodeInstruction> code) =>
        NativePatchContract.ReplaceCall(code, typeof(NativeEdgeQueries),
            AccessTools.Method(typeof(JobDriver), nameof(JobDriver.Notify_PatherArrived)), nameof(NotifyArrived));

    private static void NotifyArrived(JobDriver driver)
    {
        var pawn = driver.pawn;
        if (pawn?.CurJob?.exitMapOnArrival == true && pawn.Faction != Faction.OfPlayerSilentFail &&
            pawn.Map is { } map && ABBands.CompOf(map) is { Banded: true } bands)
        {
            nativeSeamExit(map, bands, pawn);
            if (!pawn.Spawned || pawn.CurJob != driver.job)
                return;
        }
        driver.Notify_PatherArrived();
    }

    private static void InstallExitRecovery()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".surface-exit-recovery");
        try
        {
            HarmonyMethod Hook(string name) => new(typeof(NativeEdgeQueries), name)
                { priority = Priority.Last, after = new[] { "astryl.asabovesobelow" } };
            harmony.Patch(AccessTools.DeclaredMethod(typeof(RCellFinder), nameof(RCellFinder.TryFindBestExitSpot)),
                postfix: Hook(nameof(AfterBest)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(RCellFinder), nameof(RCellFinder.TryFindRandomExitSpot)),
                postfix: Hook(nameof(AfterRandom)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Map edges", "AASB2 surface exit after native failure", error);
        }
    }

    private static void AfterBest(Pawn pawn, ref IntVec3 spot, TraverseMode mode, bool canBash,
        bool __runOriginal, ref bool __result) => RecoverSurface(pawn, ref spot, mode, canBash, __runOriginal, ref __result);

    private static void AfterRandom(Pawn pawn, ref IntVec3 spot, TraverseMode mode,
        bool __runOriginal, ref bool __result) => RecoverSurface(pawn, ref spot, mode, false, __runOriginal, ref __result);

    private static void RecoverSurface(Pawn pawn, ref IntVec3 spot, TraverseMode mode, bool canBash,
        bool ran, ref bool result)
    {
        if (result || !ran || pawn is not { Spawned: true } || pawn.Faction == Faction.OfPlayerSilentFail ||
            ABMod.Settings?.crossLevelTravel != true || pawn.Map is not Map map ||
            ABBands.CompOf(map) is not { Banded: true })
            return;

        if (ABBandEdges.TryRandomSurfaceEdgeCell(map, cell => cell.Standable(map) && !cell.Fogged(map) &&
            pawn.CanReach(cell, PathEndMode.OnCell, Danger.Deadly, canBash, false, mode), out var recovered))
        {
            spot = recovered;
            result = true;
        }
    }
}
