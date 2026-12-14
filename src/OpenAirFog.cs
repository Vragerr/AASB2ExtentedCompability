using System;
using System.Collections.Generic;
using System.Linq;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility;

internal static class OpenAirFog
{
    private delegate bool TerrainPrinter(SectionLayer_ABBelowV2 layer, Map map, TerrainGrid terrain,
        IntVec3 lower, IntVec3 opening, float altitude, int slot, int depth, int levels, bool erode, out bool opaque);
    private static TerrainPrinter print;
    private static Action<SectionLayer_ABBelowV2, LayerSubMesh, IntVec3, float, Color32> addQuad;
    private static Func<MapDrawLayer, Map> mapOf;
    private static Action<MapDrawLayer, MeshParts> clearMeshes, finalizeMeshes;
    [ThreadStatic] private static Dictionary<Section, Dictionary<IntVec3, IntVec3>> surfaces;
    [ThreadStatic] private static Dictionary<IntVec3, IntVec3> snow, sand;
    [ThreadStatic] private static List<GlassStaticPrint.Vertex> clipA, clipB;
    private static int terrainCells, failedCells;
    internal static string Status => $"show={Show}, registered={Ready}, terrain={terrainCells}, fallback={failedCells}";
    internal static bool Ready { get; private set; }
    internal static bool Show => CompatibilityStatus.FloorSettings?.ShowLowerFloorFog != false;
    internal static string Failure { get; private set; }

    internal static void Install()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".open-air-fog");
        try
        {
            var layer = typeof(SectionLayer_ABBelowV2);
            var fan = AccessTools.DeclaredMethod(layer, "EmitBelowFogFan",
                new[] { typeof(Map), typeof(ABBandMap), typeof(FogGrid), typeof(IntVec3), typeof(IntVec3), typeof(float) });
            print = AccessTools.DeclaredMethod(layer, "PrintBelowTerrain").CreateDelegate<TerrainPrinter>();
            addQuad = AccessTools.DeclaredMethod(layer, "AddQuad")
                .CreateDelegate<Action<SectionLayer_ABBelowV2, LayerSubMesh, IntVec3, float, Color32>>();
            mapOf = AccessTools.DeclaredPropertyGetter(typeof(MapDrawLayer), "Map")
                .CreateDelegate<Func<MapDrawLayer, Map>>();
            clearMeshes = AccessTools.DeclaredMethod(typeof(MapDrawLayer), "ClearSubMeshes")
                .CreateDelegate<Action<MapDrawLayer, MeshParts>>();
            finalizeMeshes = AccessTools.DeclaredMethod(typeof(MapDrawLayer), "FinalizeMesh")
                .CreateDelegate<Action<MapDrawLayer, MeshParts>>();
            harmony.Patch(AccessTools.DeclaredMethod(layer, nameof(SectionLayer_ABBelowV2.Regenerate)),
                transpiler: new HarmonyMethod(typeof(OpenAirFog), nameof(ReplaceAirMask)));
            harmony.Patch(fan, prefix: new HarmonyMethod(typeof(OpenAirFog), nameof(ShowTerrain)));
            Ready = true;
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            Failure = error.GetBaseException().Message;
            IntegrationStatus.NoteFailure("Open air", "lower fog mesh", error);
        }
    }

    private static IEnumerable<CodeInstruction> ReplaceAirMask(IEnumerable<CodeInstruction> instructions)
    {
        var body = instructions.ToList();
        var layer = typeof(SectionLayer_ABBelowV2);
        var quad = AccessTools.DeclaredMethod(layer, "AddQuad");
        var fan = AccessTools.DeclaredMethod(layer, "EmitBelowFogFan");
        var masks = body.Where(instruction => instruction.Calls(quad)).ToArray();
        var fans = body.Where(instruction => instruction.Calls(fan)).ToArray();
        if (masks.Length != 2 || fans.Length != 2 || body.IndexOf(masks[0]) >= body.IndexOf(fans[0]) ||
            body.IndexOf(masks[1]) <= body.IndexOf(fans[0]))
            throw new InvalidOperationException("The native fogged and visible terrain branches changed.");
        NativePatchContract.Replace(body, masks[0],
            AccessTools.DeclaredMethod(typeof(OpenAirFog), nameof(DrawAirMask)));
        return NativePatchContract.ReplaceCall(NativePatchContract.ReplaceCall(body, typeof(OpenAirFog),
            clearMeshes.Method, nameof(ClearSurfaceWindows)), typeof(OpenAirFog), finalizeMeshes.Method, nameof(FinalizeSurfaces));
    }

    private static void ClearSurfaceWindows(MapDrawLayer layer, MeshParts parts)
    {
        surfaces?.Clear();
        clearMeshes(layer, parts);
    }

    private static void RecordSurface(Map map, IntVec3 lower, IntVec3 opening)
    {
        if (map.snowGrid.GetDepth(lower) <= 0f && lower.GetSandDepth(map) <= 0f ||
            map.mapDrawer.SectionAt(lower) is not Section source)
            return;
        surfaces ??= new();
        if (!surfaces.TryGetValue(source, out var cells))
            surfaces.Add(source, cells = new());
        cells[lower] = opening;
    }

    private static void FinalizeSurfaces(MapDrawLayer layer, MeshParts parts)
    {
        if (surfaces is { Count: > 0 })
        {
            var map = mapOf(layer);
            snow ??= new();
            sand ??= new();
            clipA ??= new(8);
            clipB ??= new(8);
            foreach (var pair in surfaces)
            {
                snow.Clear();
                sand.Clear();
                foreach (var cell in pair.Value)
                {
                    if (map.snowGrid.GetDepth(cell.Key) > 0f)
                        snow.Add(cell.Key, cell.Value);
                    if (cell.Key.GetSandDepth(map) > 0f)
                        sand.Add(cell.Key, cell.Value);
                }

                float altitude = AltitudeLayer.TerrainScatter.AltitudeFor() + 0.0015f;
                CopyOverlay(layer, pair.Key, typeof(SectionLayer_Snow), snow, altitude, MapMeshFlagDefOf.Snow);
                CopyOverlay(layer, pair.Key, typeof(SectionLayer_Sand), sand, altitude, MapMeshFlagDefOf.Sand);
            }
            surfaces.Clear();
        }
        finalizeMeshes(layer, parts);
    }

    private static void CopyOverlay(MapDrawLayer destination, Section section, Type type,
        Dictionary<IntVec3, IntVec3> cells, float altitude, ulong dirty)
    {
        if (cells.Count == 0 || section.GetLayer(type) is not SectionLayer source || !source.Visible)
            return;
        if (source.Dirty || (section.dirtyFlags & dirty) != 0)
            section.RegenerateSingleLayer(source);
        GlassStaticPrint.CopyNativeLayer(destination, source, cells, clipA, clipB, altitude);
    }

    private static void DrawAirMask(SectionLayer_ABBelowV2 layer, LayerSubMesh mesh, IntVec3 opening, float y, Color32 color)
    {
        if (!Show)
        {
            var map = mapOf(layer);
            var bands = ABBands.CompOf(map);
            if (ABBands.TryResolveVisibleBelow(map, bands, opening, out var lower, out _) &&
                CanShowTerrain(map, map.fogGrid, lower, opening) &&
                map.terrainGrid.TerrainAt(lower) is { } terrain && (!terrain.dontRender || terrain.isFoundation))
                return;
        }
        addQuad(layer, mesh, opening, y, color);
    }

    private static bool CanShowTerrain(Map map, FogGrid fog, IntVec3 lower, IntVec3 opening) =>
        opening.InBounds(map) && lower.InBounds(map) && !fog.IsFogged(opening) &&
        fog.IsFogged(lower) && map.terrainGrid.TerrainAt(opening) == ABDefOf.AB_OpenAir;

    private static bool ShowTerrain(SectionLayer_ABBelowV2 __instance, Map __0, ABBandMap __1, FogGrid __2,
        IntVec3 __3, IntVec3 __4, ref bool __result)
    {
        if (Show || !__4.InBounds(__0) || __2.IsFogged(__4) ||
            __0.terrainGrid.TerrainAt(__4) != ABDefOf.AB_OpenAir)
            return true;

        if (__3.InBounds(__0) && !__2.IsFogged(__3))
        {
            __result = false;
            return false;
        }
        if (!CanShowTerrain(__0, __2, __3, __4))
            return true;

        // Regenerate keeps its fogged-cell branch and skips thing and foreign-layer printing.
        try
        {
            if (print(__instance, __0, __0.terrainGrid, __3, __4, AltitudeLayer.TerrainScatter.AltitudeFor(),
                __1.Slot, 0, 1, false, out var opaque) && opaque)
            {
                RecordSurface(__0, __3, __4);
                terrainCells++;
                __result = false;
                return false;
            }
        }
        catch (Exception error)
        {
            Log.WarningOnce("[AASB2 Extended] Open-air terrain projection: " + error.GetBaseException().Message, 491826113);
        }
        failedCells++;
        return true;
    }
}
