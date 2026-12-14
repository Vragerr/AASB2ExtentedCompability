using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AASB2ExtendedCompatibility;

internal static class ScopedScatterGeometry
{
    private delegate bool PendingRect(Map map, out CellRect rect, out int band);
    private static PendingRect pending;
    private static Func<Map, bool> scoped;
    private static Func<CellRect> scopedRect;
    private static readonly MethodInfo Size = AccessTools.PropertyGetter(typeof(Map), nameof(Map.Size));
    private static readonly MethodInfo Edge = AccessTools.DeclaredMethod(typeof(GenGrid), nameof(GenGrid.CloseToEdge),
        new[] { typeof(IntVec3), typeof(Map), typeof(int) });
    internal static string Failure { get; private set; }

    internal static void Install()
    {
        InstallRockGenerationCleanup();
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".scatter-geometry");
        try
        {
            var scope = AccessTools.TypeByName("AsAboveSoBelow.ABBandScope");
            scoped = AccessTools.DeclaredMethod(scope, "AppliesTo").CreateDelegate<Func<Map, bool>>();
            scopedRect = AccessTools.PropertyGetter(scope, "Rect").CreateDelegate<Func<CellRect>>();
            pending = AccessTools.DeclaredMethod(typeof(ABShaft).Assembly.GetType("AsAboveSoBelow.ABBandedGeneration", true),
                "TryPendingSurfaceRect").CreateDelegate<PendingRect>();
            harmony.Patch(AccessTools.DeclaredMethod(typeof(RCellFinder), nameof(RCellFinder.TryFindRandomCellNearTheCenterOfTheMapWith)),
                transpiler: new HarmonyMethod(typeof(ScopedScatterGeometry), nameof(LogicalRadius)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(GenStep_Scatterer), "CanScatterAt"),
                transpiler: new HarmonyMethod(typeof(ScopedScatterGeometry), nameof(LogicalEdges)));

            var clearing = AccessTools.TypeByName("VanillaExplorationExpanded.GenStep_ScatterThingsClearPlants");
            if (clearing != null)
                harmony.Patch(AccessTools.DeclaredMethod(clearing, "ScatterAt"),
                    transpiler: new HarmonyMethod(typeof(ScopedScatterGeometry), nameof(KeepClearingOnFloor)));
            InstallLandformGround();
            InstallGenerationCells();
            InstallRockMineableGuard();
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            Failure = error.GetBaseException().Message;
            IntegrationStatus.NoteFailure("Map generation", "logical scatter geometry", error);
        }
    }

    private static AccessTools.FieldRef<bool> inRocksFromGrid;

    private static void InstallRockGenerationCleanup()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".rock-generation-cleanup");
        try
        {
            var aasb = typeof(ABBandMap).Assembly;
            var scope = aasb.GetType("AsAboveSoBelow.ABDoomedBands", true);
            var flag = AccessTools.DeclaredField(scope, "InRocksFromGrid");
            var generate = AccessTools.DeclaredMethod(typeof(GenStep_RocksFromGrid), nameof(GenStep_RocksFromGrid.Generate));
            var owner = aasb.GetType("AsAboveSoBelow.Patch_GenStep_RocksFromGrid_ABScope", true);
            var patches = Harmony.GetPatchInfo(generate);
            NativePatchContract.Require(generate, patches?.Prefixes.Any(patch => patch.PatchMethod.DeclaringType == owner) == true &&
                patches.Postfixes.Any(patch => patch.PatchMethod.DeclaringType == owner), "AASB2 rock scope");
            var rockFlag = AccessTools.StaticFieldRefAccess<bool>(flag);
            harmony.Patch(generate,
                prefix: new HarmonyMethod(typeof(ScopedScatterGeometry), nameof(BeginRockGeneration)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(ScopedScatterGeometry), nameof(EndRockGeneration)));
            inRocksFromGrid = rockFlag;
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Map generation", "rock generation cleanup", error);
        }
    }

    private static void BeginRockGeneration(Map map, out (bool InRocks, bool? RegionsEnabled) __state) =>
        __state = (inRocksFromGrid(), map?.regionAndRoomUpdater?.Enabled);

    private static void EndRockGeneration(Map map, Exception __exception, (bool InRocks, bool? RegionsEnabled) __state)
    {
        if (__exception == null)
            return;
        // A failed ore scatter skips both the game's region reset and AASB2's postfix.
        inRocksFromGrid() = __state.InRocks;
        if (__state.RegionsEnabled is bool enabled && map?.regionAndRoomUpdater is { } updater)
            updater.Enabled = enabled;
    }

    private static void InstallRockMineableGuard()
    {
        if (inRocksFromGrid == null)
            return;
        var generate = AccessTools.DeclaredMethod(typeof(GenStep_RocksFromGrid), nameof(GenStep_RocksFromGrid.Generate));
        var choose = AccessTools.DeclaredMethod(typeof(GenStep_ScatterLumpsMineable), "ChooseThingDef");
        if (Harmony.GetPatchInfo(generate)?.Transpilers.Any(patch => patch.owner == "GeologicalLandforms.Main") != true ||
            Harmony.GetPatchInfo(choose)?.Transpilers.Any(patch => patch.PatchMethod.DeclaringType?.FullName ==
                "WorldTechLevel.Patches.Patch_GenStep_ScatterLumpsMineable") != true)
            return;
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".rock-mineable-guard");
        try
        {
            harmony.Patch(choose, postfix: new HarmonyMethod(typeof(ScopedScatterGeometry), nameof(RejectInvalidRockMineable))
                { priority = Priority.Last });
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Map generation", "rock mineable result", error);
        }
    }

    private static void RejectInvalidRockMineable(GenStep_ScatterLumpsMineable __instance, ref ThingDef __result)
    {
        if (__result != null && __result.building == null && __instance.forcedLumpSize <= 0 && inRocksFromGrid() &&
            MapGenerator.mapBeingGenerated is { } map && pending != null && pending(map, out _, out _))
            __result = null;
    }

    private static IEnumerable<CodeInstruction> LogicalRadius(IEnumerable<CodeInstruction> instructions) =>
        ReplaceSites(ReplaceSites(instructions, Size, nameof(LogicalSize), 2),
            AccessTools.PropertyGetter(typeof(Map), nameof(Map.Center)), nameof(LogicalCenter), 1);

    private static IEnumerable<CodeInstruction> LogicalEdges(IEnumerable<CodeInstruction> instructions) =>
        ReplaceSites(ReplaceSites(instructions, Size, nameof(LogicalSize), 4), Edge, nameof(NearEdge), 3);

    private static IEnumerable<CodeInstruction> ReplaceSites(IEnumerable<CodeInstruction> instructions,
        MethodInfo original, string replacement, int count)
    {
        var body = instructions.ToList();
        var sites = body.Where(call => call.Calls(original)).ToArray();
        NativePatchContract.Require(original, sites.Length == count, "Scatter geometry callsites");
        var method = AccessTools.DeclaredMethod(typeof(ScopedScatterGeometry), replacement);
        foreach (var site in sites)
            NativePatchContract.Replace(body, site, method);
        return body;
    }

    private static IEnumerable<CodeInstruction> KeepClearingOnFloor(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, typeof(ScopedScatterGeometry),
            AccessTools.DeclaredMethod(typeof(GenRadial), nameof(GenRadial.RadialCellsAround),
                new[] { typeof(IntVec3), typeof(float), typeof(bool) }),
            nameof(ScopedCells), new CodeInstruction(OpCodes.Ldarg_2));

    private static void InstallGenerationCells()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".generation-cells");
        try
        {
            HarmonyMethod Hook(string name) => new(typeof(ScopedScatterGeometry), name) { priority = Priority.First };
            harmony.Patch(AccessTools.DeclaredMethod(typeof(CellFinder), nameof(CellFinder.RandomCell), new[] { typeof(Map) }),
                prefix: Hook(nameof(RandomInBand)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(CellFinder), nameof(CellFinder.RandomNotEdgeCell)),
                prefix: Hook(nameof(RandomInInterior)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(CellFinder), nameof(CellFinder.TryFindRandomCell),
                new[] { typeof(Map), typeof(Predicate<IntVec3>), typeof(IntVec3).MakeByRefType() }),
                transpiler: Hook(nameof(TranslateSweep)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Map generation", "random cell bounds", error);
        }
    }

    private static bool RandomInBand(Map map, ref IntVec3 __result) => RandomInInterior(0, map, ref __result);

    private static bool RandomInInterior(int minEdgeDistance, Map map, ref IntVec3 __result)
    {
        if (!TryRect(map, out var rect))
            return true;
        rect = rect.ContractedBy(minEdgeDistance);
        __result = rect.Width > 0 && rect.Height > 0 ? rect.RandomCell : IntVec3.Invalid;
        return false;
    }

    private static IEnumerable<CodeInstruction> TranslateSweep(IEnumerable<CodeInstruction> instructions)
    {
        var body = ReplaceSites(instructions, Size, nameof(LogicalSize), 2).ToList();
        var ctor = AccessTools.Constructor(typeof(IntVec3), new[] { typeof(int), typeof(int), typeof(int) });
        var cells = body.Where(op => op.opcode == OpCodes.Newobj && Equals(op.operand, ctor)).ToArray();
        NativePatchContract.Require(ctor, cells.Length == 2, "Native random cell fallback");
        foreach (var cell in cells)
            NativePatchContract.Replace(body, cell, AccessTools.DeclaredMethod(typeof(ScopedScatterGeometry), nameof(SweepCell)),
                new CodeInstruction(OpCodes.Ldarg_0));
        return body;
    }

    private static IntVec3 SweepCell(int x, int y, int z, Map map) => TryRect(map, out var rect)
        ? new IntVec3(x + rect.minX, y, z + rect.minZ) : new IntVec3(x, y, z);

    private static void InstallLandformGround()
    {
        var type = AccessTools.TypeByName("GeologicalLandforms.BiomeGrid");
        var original = AccessTools.DeclaredMethod(type, "UpdateOpenGroundFraction");
        if (original == null)
            return;
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".landform-ground");
        try
        {
            harmony.Patch(original, transpiler: new HarmonyMethod(typeof(ScopedScatterGeometry), nameof(LogicalGround)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Map generation", "landform open ground fraction", error);
        }
    }

    private static IEnumerable<CodeInstruction> LogicalGround(IEnumerable<CodeInstruction> instructions)
    {
        var body = NativePatchContract.ReplaceCall(instructions, typeof(ScopedScatterGeometry),
            AccessTools.PropertyGetter(typeof(Map), nameof(Map.AllCells)), nameof(GroundCells));
        return NativePatchContract.ReplaceCall(body, typeof(ScopedScatterGeometry),
            AccessTools.PropertyGetter(typeof(CellIndices), nameof(CellIndices.NumGridCells)), nameof(GroundArea),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(typeof(MapComponent), "map")));
    }

    private static IEnumerable<IntVec3> GroundCells(Map map) => TryRect(map, out var rect) ? rect.Cells : map.AllCells;
    private static int GroundArea(ref CellIndices indices, Map map) => TryRect(map, out var rect) ? rect.Area : indices.NumGridCells;

    private static bool TryRect(Map map, out CellRect rect)
    {
        rect = default;
        if (CompatibilityStatus.FloorSettings?.EnableScatterGeometry != true || MapGenerator.mapBeingGenerated != map || map == null)
            return false;
        if (!scoped(map))
            return pending(map, out rect, out _);
        rect = scopedRect();
        return true;
    }

    private static IntVec3 LogicalCenter(Map map) => TryRect(map, out var rect) ? rect.CenterCell : map.Center;

    private static IntVec3 LogicalSize(Map map) =>
        TryRect(map, out var rect) ? new IntVec3(rect.Width, map.Size.y, rect.Height) : map.Size;

    private static bool NearEdge(IntVec3 cell, Map map, int distance) =>
        TryRect(map, out var rect)
            ? cell.x - rect.minX < distance || rect.maxX - cell.x < distance ||
              cell.z - rect.minZ < distance || rect.maxZ - cell.z < distance
            : cell.CloseToEdge(map, distance);

    private static IEnumerable<IntVec3> ScopedCells(IntVec3 center, float radius, bool includeCenter, Map map)
    {
        var cells = GenRadial.RadialCellsAround(center, radius, includeCenter);
        return TryRect(map, out var rect) ? cells.Where(cell => rect.Contains(cell)) : cells;
    }
}
