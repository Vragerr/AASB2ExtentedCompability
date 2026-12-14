using System;
using System.Linq;
using AsAboveSoBelow;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility;

internal static class MinimapBandRefresh
{
    internal const string Owner = CompatibilityStatus.HarmonyId + ".minimap-band-refresh";
    private static AccessTools.FieldRef<Map> cachedMap;
    private static AccessTools.FieldRef<Texture2D> texture;
    private static AccessTools.FieldRef<Color[,]> pixels;
    private static AccessTools.FieldRef<bool[]> dirty;
    private static AccessTools.FieldRef<int> lastMap;
    private static AccessTools.FieldRef<int> lastBand;
    private static Func<Map, bool, Texture2D> update;
    private static int requestedMap = -1;
    private static int requestedBand = -1;

    internal static void Install()
    {
        if (!ModsConfig.IsActive("dubwise.dubsmintminimap"))
            return;
        try
        {
            var compat = typeof(ABBandMap).Assembly.GetType("AsAboveSoBelow.DubsMintMinimapCompat", true);
            var draw = AccessTools.DeclaredMethod(compat, "DrawBandMinimap");
            var refresh = AccessTools.PropertyGetter(compat, "UpdateMapTexTarget")?.Invoke(null, null) as System.Reflection.MethodInfo;
            NativePatchContract.Require(refresh, refresh != null &&
                Harmony.GetPatchInfo(refresh)?.Prefixes.Any(patch => patch.PatchMethod.DeclaringType?.FullName ==
                    "AsAboveSoBelow.Patch_DubsMinimap_ABBandTextureRefresh") == true, "AASB2 minimap texture refresh");
            var window = refresh.DeclaringType;
            cachedMap = AccessTools.StaticFieldRefAccess<Map>(AccessTools.DeclaredField(window, "map"));
            texture = AccessTools.StaticFieldRefAccess<Texture2D>(AccessTools.DeclaredField(window, "MapTexture"));
            pixels = AccessTools.StaticFieldRefAccess<Color[,]>(AccessTools.DeclaredField(window, "pixels"));
            dirty = AccessTools.StaticFieldRefAccess<bool[]>(AccessTools.DeclaredField(window, "dirtyGirls"));
            lastMap = AccessTools.StaticFieldRefAccess<int>(AccessTools.DeclaredField(compat, "lastMapId"));
            lastBand = AccessTools.StaticFieldRefAccess<int>(AccessTools.DeclaredField(compat, "lastBand"));
            update = refresh.CreateDelegate<Func<Map, bool, Texture2D>>();
            new Harmony(Owner).Patch(draw, prefix: new HarmonyMethod(typeof(MinimapBandRefresh), nameof(RefreshBand)));
        }
        catch (Exception error)
        {
            IntegrationStatus.NoteFailure("Dubs Mint Minimap", "active floor refresh", error);
        }
    }

    private static void RefreshBand()
    {
        if (Event.current?.type != EventType.Repaint || cachedMap() is not { } map || map != Find.CurrentMap ||
            ABBands.CompOf(map) is not { Banded: true })
            return;
        int view = ABBandView.CurrentBand(map);
        if (lastMap() == map.uniqueID && lastBand() == view)
        {
            requestedMap = -1;
            return;
        }
        if (requestedMap == map.uniqueID && requestedBand == view)
            return;
        var size = map.Size;
        if (texture() is not { } image || image == null || image.width != size.x || image.height != size.z ||
            pixels() is not { } colors || colors.GetLength(0) != size.x || colors.GetLength(1) != size.z ||
            dirty()?.Length != map.Area)
            return;

        requestedMap = map.uniqueID;
        requestedBand = view;
        try { update(map, false); }
        catch (Exception error) { IntegrationStatus.NoteFailure("Dubs Mint Minimap", "active floor refresh", error); }
    }
}
