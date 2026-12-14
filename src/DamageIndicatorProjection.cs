using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility;

internal static class DamageIndicatorProjection
{
    internal const string Package = "caesarv6.damageindicators";
    internal const string Owner = CompatibilityStatus.HarmonyId + ".damage-indicators";
    private delegate bool Localize(Map map, Vector3 position, out Vector3 projected);
    private sealed record Source(Thing Receiver, IntVec3 Cell, bool VisibleAtCreation);
    private static readonly ConditionalWeakTable<MoteText, Source> sources = new();
    private static readonly ConditionalWeakTable<Map, List<MoteText>> indicators = new();
    private static Action<float, Map, Vector3, string> nativeThrow;
    private static Localize localize;
    [ThreadStatic] private static Thing capturing;
    [ThreadStatic] private static MoteText projecting;
    internal static bool Installed { get; private set; }

    internal static void Install()
    {
        if (!ModsConfig.IsActive(Package) || CompatibilityStatus.FloorSettings?.EnableDamageIndicators != true)
            return;
        var harmony = new Harmony(Owner);
        try
        {
            var patch = AccessTools.TypeByName("DamageMotes.DamageMotes_Patch");
            var produce = AccessTools.DeclaredMethod(patch, "Postfix");
            var emit = AccessTools.DeclaredMethod(patch, "ThrowDamageMote");
            var throwText = AccessTools.DeclaredMethod(typeof(MoteMaker), nameof(MoteMaker.ThrowText),
                new[] { typeof(Vector3), typeof(Map), typeof(string), typeof(Color), typeof(float) });
            var projection = typeof(ABBandMap).Assembly.GetType("AsAboveSoBelow.ABBelowOverlays", true);
            nativeThrow = emit.CreateDelegate<Action<float, Map, Vector3, string>>();
            localize = AccessTools.DeclaredMethod(projection, "TryLocalizeToView").CreateDelegate<Localize>();
            HarmonyMethod Hook(string name) => new(typeof(DamageIndicatorProjection), name);
            harmony.Patch(produce, transpiler: Hook(nameof(ScopeDamageText)));
            harmony.Patch(throwText, transpiler: Hook(nameof(TrackDamageText)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(MoteText), nameof(MoteText.DrawGUIOverlay)),
                transpiler: Hook(nameof(LocalizeText)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ThingOverlays), nameof(ThingOverlays.ThingOverlaysOnGUI)),
                postfix: Hook(nameof(DrawTracked)));
            Installed = true;
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(Owner);
            IntegrationStatus.NoteFailure("Damage Indicators", "native text overlay", error);
        }
    }

    private static IEnumerable<CodeInstruction> ScopeDamageText(IEnumerable<CodeInstruction> body, MethodBase original) =>
        NativePatchContract.ReplaceCall(body, typeof(DamageIndicatorProjection),
            AccessTools.DeclaredMethod(original.DeclaringType, "ThrowDamageMote"), nameof(ThrowDamageText), new CodeInstruction(OpCodes.Ldarg_1));

    private static void ThrowDamageText(float damage, Map map, Vector3 location, string text, Thing receiver)
    {
        var previous = capturing;
        capturing = ABBands.CompOf(map) is { Banded: true } ? receiver : null;
        try { nativeThrow(damage, map, location, text); }
        finally { capturing = previous; }
    }

    private static IEnumerable<CodeInstruction> TrackDamageText(IEnumerable<CodeInstruction> body) =>
        NativePatchContract.ReplaceCall(body, typeof(DamageIndicatorProjection),
            AccessTools.DeclaredMethod(typeof(GenSpawn), nameof(GenSpawn.Spawn),
                new[] { typeof(Thing), typeof(IntVec3), typeof(Map), typeof(WipeMode) }), nameof(SpawnText));

    private static Thing SpawnText(Thing thing, IntVec3 cell, Map map, WipeMode wipe)
    {
        var spawned = GenSpawn.Spawn(thing, cell, map, wipe);
        if (capturing is { } receiver && spawned is MoteText { Spawned: true } mote && cell.InBounds(map))
        {
            bool visible = !cell.Fogged(map) && (receiver is not Pawn pawn || !pawn.IsHiddenFromPlayer());
            sources.Add(mote, new Source(receiver, cell, visible));
            if (visible && map == Find.CurrentMap)
                indicators.GetOrCreateValue(map).Add(mote);
        }
        return spawned;
    }

    private static IEnumerable<CodeInstruction> LocalizeText(IEnumerable<CodeInstruction> body) =>
        NativePatchContract.ReplaceCall(body, typeof(DamageIndicatorProjection),
            AccessTools.DeclaredMethod(typeof(GenMapUI), nameof(GenMapUI.DrawText),
                new[] { typeof(Vector2), typeof(string), typeof(Color) }), nameof(DrawText), new CodeInstruction(OpCodes.Ldarg_0));

    private static void DrawText(Vector2 world, string text, Color color, MoteText mote)
    {
        if (!sources.TryGetValue(mote, out var source) || ABBands.CompOf(mote.Map) is not { Banded: true } bands ||
            bands.BandOf(source.Cell) == ABBandView.CurrentBand(mote.Map))
        {
            GenMapUI.DrawText(world, text, color);
            return;
        }
        if (projecting == mote && TryProject(mote.Map, source, new Vector3(world.x, 0f, world.y), out var projected))
            GenMapUI.DrawText(new Vector2(projected.x, projected.z), text, color);
    }

    private static bool TryProject(Map map, Source source, Vector3 location, out Vector3 projected)
    {
        projected = location;
        if (!source.VisibleAtCreation || source.Cell.Fogged(map) || (source.Receiver is Pawn pawn && pawn.IsHiddenFromPlayer()) ||
            !localize(map, source.Cell.ToVector3Shifted(), out var anchor) ||
            !localize(map, location, out projected))
            return false;
        return Find.CameraDriver.CurrentViewRect.Contains(anchor.ToIntVec3());
    }

    private static void DrawTracked()
    {
        if (Event.current?.type != EventType.Repaint || Find.CurrentMap is not { } map ||
            ABBands.CompOf(map) is not { Banded: true } bands || !indicators.TryGetValue(map, out var active))
            return;
        int viewedBand = ABBandView.CurrentBand(map);
        for (int i = active.Count - 1; i >= 0; i--)
        {
            var mote = active[i];
            if (!mote.Spawned || mote.Map != map)
            {
                active.RemoveAt(i);
                continue;
            }
            if (!sources.TryGetValue(mote, out var source) || bands.BandOf(source.Cell) == viewedBand ||
                !TryProject(map, source, mote.exactPosition, out _))
                continue;
            var previous = projecting;
            projecting = mote;
            try { mote.DrawGUIOverlay(); }
            finally { projecting = previous; }
        }
    }
}
