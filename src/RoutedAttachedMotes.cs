using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Reflection.Emit;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility;

internal static class RoutedAttachedMotes
{
    private sealed record Attachment(Projectile Shot, Vector3 Start, Vector3 Entrance, Vector3 Exit, Vector3 Aim);
    private static readonly ConditionalWeakTable<MoteDualAttached, Attachment> attached = new();
    private static readonly ConditionalWeakTable<Projectile, Attachment> projectileRoutes = new();
    private static readonly ConditionalWeakTable<Map, List<System.WeakReference<MoteDualAttached>>> visible = new();
    private static AccessTools.FieldRef<MoteDualAttached, MoteAttachLink> second;
    private static Action<MoteDualAttached, Vector3, bool> draw;
    private static Action<Projectile> beamImpact;
    [ThreadStatic] private static MoteDualAttached drawing;
    [ThreadStatic] private static Map terminalMap;

    internal static void Install()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".routed-attached-motes");
        try
        {
            second = AccessTools.FieldRefAccess<MoteDualAttached, MoteAttachLink>("link2");
            var drawAt = AccessTools.DeclaredMethod(typeof(MoteDualAttached), "DrawAt");
            draw = AccessTools.MethodDelegate<Action<MoteDualAttached, Vector3, bool>>(drawAt, virtualCall: false);
            var overlay = AccessTools.DeclaredMethod(typeof(MoteMaker), nameof(MoteMaker.MakeInteractionOverlay),
                new[] { typeof(ThingDef), typeof(TargetInfo), typeof(TargetInfo), typeof(Vector3), typeof(Vector3) });
            harmony.Patch(overlay, postfix: new HarmonyMethod(typeof(RoutedAttachedMotes), nameof(Observe)));
            harmony.Patch(drawAt, prefix: new HarmonyMethod(typeof(RoutedAttachedMotes), nameof(UseNativeLocalDraw)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings)),
                postfix: new HarmonyMethod(typeof(RoutedAttachedMotes), nameof(DrawRouted)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Dynamic projection", "two-point projectile motes", error);
            return;
        }
        InstallInstantBeam();
        InstallTerminal();
    }

    private static bool instantBeamReady;
    internal static bool UsesInstantBeam(Projectile shot) => instantBeamReady && shot.GetType() == typeof(Beam);

    private static void InstallInstantBeam()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".routed-instant-beam");
        try
        {
            var launch = AccessTools.DeclaredMethod(typeof(Beam), nameof(Projectile.Launch), BandProjectileFlight.LaunchArguments);
            var impact = AccessTools.DeclaredMethod(typeof(Projectile), "ImpactSomething");
            beamImpact = AccessTools.MethodDelegate<Action<Projectile>>(impact);
            NativePatchContract.RequireCalls(launch,
                AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.Launch), BandProjectileFlight.LaunchArguments),
                1, "Native instant beam delegates launch");
            harmony.Patch(launch, transpiler: new HarmonyMethod(typeof(RoutedAttachedMotes), nameof(InstantBeamGeometry)));
            instantBeamReady = true;
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Dynamic projection", "instant two-point beam", error);
        }
    }

    private static IEnumerable<CodeInstruction> InstantBeamGeometry(IEnumerable<CodeInstruction> code)
    {
        var overlay = AccessTools.DeclaredMethod(typeof(MoteMaker), nameof(MoteMaker.MakeInteractionOverlay),
            new[] { typeof(ThingDef), typeof(TargetInfo), typeof(TargetInfo), typeof(Vector3), typeof(Vector3) });
        var local = NativePatchContract.ReplaceCall(code, typeof(RoutedAttachedMotes), overlay, nameof(InstantBeamOverlay),
            new CodeInstruction(OpCodes.Ldarg_0));
        return NativePatchContract.ReplaceCall(local, typeof(RoutedAttachedMotes),
            AccessTools.DeclaredMethod(typeof(Projectile), "ImpactSomething"), nameof(InstantBeamImpact));
    }

    private static MoteDualAttached InstantBeamOverlay(ThingDef def, TargetInfo a, TargetInfo b,
        Vector3 offsetA, Vector3 offsetB, Projectile shot)
    {
        if (!shot.Spawned)
            return null;
        if (!BandDraw.Enabled || !BandProjectileFlight.TryEffectSegments(shot, out var start, out var entry, out var exit))
            return MoteMaker.MakeInteractionOverlay(def, a, b, offsetA, offsetB);
        var map = shot.Map;
        var packed = (BandProjectileFlight.AttachedDestination(shot) - start).Yto0().normalized;
        var direction = (entry - start).Yto0().normalized;
        if (direction != Vector3.zero)
            MoteMaker.MakeInteractionOverlay(def, a, new TargetInfo(entry.ToIntVec3(), map),
                RemapOffset(offsetA, packed, direction), Vector3.zero);
        return MoteMaker.MakeInteractionOverlay(def, new TargetInfo(exit.ToIntVec3(), map), b, Vector3.zero, offsetB);
    }

    private static void InstantBeamImpact(Projectile shot)
    {
        if (!shot.Spawned)
            return;
        if (BandProjectileFlight.TryEffectSegments(shot, out _, out _, out var exit) &&
            ABBands.CompOf(shot.Map) is { } bands)
        {
            var end = BandProjectileFlight.AttachedDestination(shot).ToIntVec3();
            if (end.InBounds(shot.Map) && !bands.InGutter(end) && bands.BandOf(end) == bands.BandOf(exit.ToIntVec3()))
                shot.Position = end;
        }
        beamImpact(shot);
    }

    private static void InstallTerminal()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".routed-attached-terminal");
        try
        {
            var trigger = AccessTools.DeclaredMethod(typeof(Effecter), nameof(Effecter.Trigger),
                new[] { typeof(TargetInfo), typeof(TargetInfo), typeof(int) });
            harmony.Patch(trigger, prefix: new HarmonyMethod(typeof(RoutedAttachedMotes), nameof(PrepareTerminalEffect))
                { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(RoutedAttachedMotes), nameof(EndTerminalEffect)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(SubEffecter_Sprayer), "MakeMote"),
                transpiler: new HarmonyMethod(typeof(RoutedAttachedMotes), nameof(UseTerminalVisibility)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Dynamic projection", "projectile terminal orientation", error);
        }
    }

    private static void PrepareTerminalEffect(TargetInfo __0, ref TargetInfo __1, out Map __state)
    {
        __state = terminalMap;
        if (BandProjectileFlight.TerminalProjectile(__0) is not { Launcher: { } source } shot || __1.Thing != source)
            return;
        var local = __1;
        if (BandProjectileFlight.TryAttachedRoute(shot, out var start, out var entrance, out var exit))
            local = LocalTerminalReference(__0, __1, start, entrance, exit);
        else if (projectileRoutes.TryGetValue(shot, out var route))
            local = LocalTerminalReference(__0, __1, route.Start, route.Entrance, route.Exit);
        if (local == __1)
            return;
        __1 = local;
        terminalMap = __0.Map;
    }

    private static void EndTerminalEffect(Map __state) => terminalMap = __state;

    private static IEnumerable<CodeInstruction> UseTerminalVisibility(IEnumerable<CodeInstruction> code)
    {
        var native = AccessTools.DeclaredMethod(typeof(GenView), nameof(GenView.ShouldSpawnMotesAt),
            new[] { typeof(Vector3), typeof(Map), typeof(bool) });
        var body = new List<CodeInstruction>(code);
        var sites = body.FindAll(op => op.Calls(native));
        NativePatchContract.Require(native, sites.Count == 2, "Native terminal Mote and Fleck visibility");
        var projected = AccessTools.DeclaredMethod(typeof(RoutedAttachedMotes), nameof(TerminalVisible));
        foreach (var site in sites)
            NativePatchContract.Replace(body, site, projected);
        return body;
    }

    private static bool TerminalVisible(Vector3 position, Map map, bool drawOffscreen)
    {
        if (position.ShouldSpawnMotesAt(map, drawOffscreen))
            return true;
        if (map != terminalMap || map == null || Find.CurrentMap != map ||
            ABBands.CompOf(map) is not { Banded: true } bands)
            return false;

        var cell = position.ToIntVec3();
        int source = bands.BandOf(cell), view = ABBandView.CurrentBand(map);
        if (source >= view || !cell.InBounds(map) || bands.InGutter(cell) || cell.Fogged(map))
            return false;
        var upper = bands.Translate(cell, view);
        if (!upper.InBounds(map) || upper.Fogged(map) || !BandDraw.ColumnOpen(map, bands, upper, view, source))
            return false;
        position.z += upper.z - cell.z;
        return position.ShouldSpawnMotesAt(map, drawOffscreen);
    }

    private static TargetInfo LocalTerminalReference(TargetInfo impact, TargetInfo launcher,
        Vector3 start, Vector3 entrance, Vector3 exit)
    {
        if (BandDraw.Enabled &&
            impact.Map is { } map && ABBands.CompOf(map) is { Banded: true } bands &&
            bands.BandOf(impact.Cell) == bands.BandOf(exit.ToIntVec3()) &&
            bands.BandOf(impact.Cell) != bands.BandOf(launcher.Cell))
        {
            var reference = exit.ToIntVec3();
            if (reference == impact.Cell)
            {
                var incoming = entrance.ToIntVec3() - start.ToIntVec3();
                reference -= new IntVec3(Math.Sign(incoming.x), 0, Math.Sign(incoming.z));
            }
            if (bands.RectOfBand(bands.BandOf(impact.Cell)).Contains(reference))
                return new TargetInfo(reference, map);
        }
        return launcher;
    }
    private static void Observe(TargetInfo B, MoteDualAttached __result)
    {
        if (!BandDraw.Enabled || B.Thing is not Projectile shot ||
            __result is not { Map: { } map, def.mote.scaleToConnectTargets: true, def.mote.rotateTowardsTarget: true } ||
            !BandProjectileFlight.TryAttachedRoute(shot, out var start, out var entrance, out var exit))
            return;
        var aim = (BandProjectileFlight.AttachedDestination(shot) - start).Yto0().normalized;
        attached.Add(__result, projectileRoutes.GetValue(shot, _ => new(shot, start, entrance, exit, aim)));
        visible.GetOrCreateValue(map).Add(new(__result));
    }

    private static bool UseNativeLocalDraw(MoteDualAttached __instance) =>
        drawing == __instance || !BandDraw.Enabled || !attached.TryGetValue(__instance, out _);

    private static void DrawRouted(Map ___map)
    {
        if (!BandDraw.Enabled || !DebugViewSettings.drawThingsDynamic || ___map != Find.CurrentMap ||
            ___map.Disposed || Find.CameraDriver == null || !visible.TryGetValue(___map, out var motes) ||
            ABBands.CompOf(___map) is not { Banded: true } bands)
            return;

        int view = ABBandView.CurrentBand(___map);
        var camera = Find.CameraDriver.CurrentViewRect;
        for (int i = motes.Count - 1; i >= 0; i--)
        {
            if (!motes[i].TryGetTarget(out var mote) || !mote.Spawned || mote.Map != ___map)
            {
                motes.RemoveAt(i);
                continue;
            }

            if (!attached.TryGetValue(mote, out var route))
                continue;
            var tip = BandProjectileFlight.AttachedTip(route.Shot);
            int source = bands.BandOf(route.Start.ToIntVec3());
            int receiver = bands.BandOf(route.Exit.ToIntVec3());
            var a = view == source ? route.Start : route.Exit;
            var b = view == source && bands.BandOf(tip.ToIntVec3()) != source ? route.Entrance : tip;
            if (view != source && (view != receiver || bands.BandOf(tip.ToIntVec3()) != receiver))
                continue;
            var cellA = a.ToIntVec3();
            var cellB = b.ToIntVec3();
            if (!bands.RectOfBand(view).Contains(cellA) || !bands.RectOfBand(view).Contains(cellB) ||
                cellA.Fogged(___map) || cellB.Fogged(___map) || !IntersectsView(cellA, cellB, camera))
                continue;

            var heading = (b - a).Yto0();
            if (heading.MagnitudeHorizontalSquared() <= 0.0001f)
                continue;
            if (view == source)
                a += RemapOffset(mote.link1.GetOffset(), route.Aim, heading.normalized);
            if (view == receiver || b == tip)
                b += RemapOffset(second(mote).GetOffset(), route.Aim, heading.normalized);
            try { DrawNativeSpan(mote, ___map, a, b); }
            catch (Exception error)
            {
                attached.Remove(mote);
                motes.RemoveAt(i);
                Log.WarningOnce("[AASB2 Extended] Routed overlay draw failed: " + error.GetBaseException().Message, 30519502);
            }
        }
    }

    private static bool IntersectsView(IntVec3 a, IntVec3 b, CellRect camera) =>
        Math.Max(a.x, b.x) >= camera.minX && Math.Min(a.x, b.x) <= camera.maxX &&
        Math.Max(a.z, b.z) >= camera.minZ && Math.Min(a.z, b.z) <= camera.maxZ;

    private static Vector3 RemapOffset(Vector3 offset, Vector3 packed, Vector3 local)
    {
        if (packed == Vector3.zero)
            return offset;
        float along = Vector3.Dot(offset, packed);
        float lateral = Vector3.Dot(offset, new Vector3(-packed.z, 0f, packed.x));
        return local * along + new Vector3(-local.z, 0f, local.x) * lateral + Vector3.up * offset.y;
    }

    private static void DrawNativeSpan(MoteDualAttached mote, Map map, Vector3 start, Vector3 end)
    {
        var firstLink = mote.link1;
        var secondLink = second(mote);
        var previousDraw = drawing;
        var position = mote.exactPosition;
        var scale = mote.linearScale;
        var angle = mote.exactRotation;
        try
        {
            var a = start.ToIntVec3();
            var b = end.ToIntVec3();
            mote.link1 = new MoteAttachLink(new TargetInfo(a, map), start - a.ToVector3Shifted());
            second(mote) = new MoteAttachLink(new TargetInfo(b, map), end - b.ToVector3Shifted());
            drawing = mote;
            draw(mote, start, false);
        }
        finally
        {
            drawing = previousDraw;
            mote.link1 = firstLink;
            second(mote) = secondLink;
            mote.exactPosition = position;
            mote.linearScale = scale;
            mote.exactRotation = angle;
        }
    }
}
