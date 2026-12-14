using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility;

// CeleTech keeps ownership of its persistent beam, retargeting, heat and damage.
internal static class CeleTechLaser
{
    private sealed record Scope(Verb Verb, ABBandMap Bands, IntVec3 Entrance, IntVec3 Exit, int Floor, bool Instant = false);
    [ThreadStatic] private static Scope active;
    private static FieldInfo lastBeamEnd;

    internal static void Install(Harmony harmony)
    {
        var type = CeleTechTurrets.TypeOf("Verb_Laser_Sustain");
        lastBeamEnd = AccessTools.DeclaredField(type, "lastBeamEndPos");
        NativePatchContract.Require(null, lastBeamEnd?.FieldType == typeof(Vector3), "Native sustained beam endpoint");
        foreach (var name in new[] { nameof(Verb.WarmupComplete), nameof(Verb.BurstingTick), "TryCastShot" })
            harmony.Patch(AccessTools.DeclaredMethod(type, name), prefix: Hook(nameof(Begin)),
                transpiler: name == "TryCastShot" ? null : Hook(nameof(LocalGeometry)), finalizer: Hook(nameof(End)));
        harmony.Patch(AccessTools.DeclaredMethod(type, "ApplyDamage"), transpiler: Hook(nameof(LocalGeometry)));
        harmony.Patch(AccessTools.DeclaredMethod(type, "FindRetargetCandidate"), postfix: Hook(nameof(KeepReceiver)));
        harmony.Patch(AccessTools.PropertyGetter(type, nameof(Verb.AimAngleOverride)), postfix: Hook(nameof(LocalAim)));
        PsycastAreas.EnsureBlastCells();
        var instant = CeleTechTurrets.TypeOf("Projectile_FakeBulletLaser");
        var receiver = CeleTechTurrets.TypeOf("Comp_LaserData_Instant");
        var findPawns = AccessTools.DeclaredMethod(receiver, "GetNonFriendlyPawnsOnLine");
        linePawns = HarmonyLib.MethodInvoker.GetHandler(findPawns);
        var visual = AccessTools.DeclaredMethod(receiver, "DoLaserVisual");
        drawInstant = HarmonyLib.MethodInvoker.GetHandler(visual);
        harmony.Patch(AccessTools.DeclaredMethod(instant, "Tick"), prefix: Hook(nameof(CompleteInstant)));
        harmony.Patch(AccessTools.DeclaredMethod(instant, "Impact", new[] { typeof(Thing), typeof(bool), typeof(LocalTargetInfo) }),
            prefix: Hook(nameof(BeginInstant)), finalizer: Hook(nameof(End)));
        harmony.Patch(AccessTools.DeclaredMethod(receiver, "FireLaser"),
            prefix: Hook(nameof(LocalInstantOrigin)), transpiler: Hook(nameof(LocalInstantLine)));
        harmony.Patch(visual, prefix: Hook(nameof(SplitInstantVisual)));
    }

    private static HarmonyMethod Hook(string name) => new(typeof(CeleTechLaser), name);

    private static bool Begin(Verb __instance, out Scope __state)
    {
        __state = active;
        var caster = __instance.Caster as Building_Turret;
        if (!CeleTechTurrets.Owns(caster))
            return true;
        var target = __instance.CurrentTarget;
        var aim = target;
        if (__instance.Bursting && (!target.IsValid || target.Thing is { Destroyed: true } ||
            target.Thing is Pawn { Dead: true }))
        {
            // The native burst retargets from its previous beam endpoint, even after the target is gone.
            aim = ((Vector3)lastBeamEnd.GetValue(__instance)).ToIntVec3();
        }
        if (!CeleTechTurrets.Crosses(caster.Map, caster.Position, aim, out var bands))
            return true;
        if (!TryScope(caster, __instance, aim, bands, out var scope))
        {
            __instance.Reset();
            return false;
        }
        active = scope;
        return true;
    }

    private static bool TryScope(Building_Turret caster, Verb verb, LocalTargetInfo aim, ABBandMap bands, out Scope scope)
    {
        scope = null;
        if (!CeleTechTurrets.TryAttackRoute(caster, verb, aim, bands, out var route))
            return false;
        scope = new Scope(verb, bands, bands.Translate(route.opening, route.rootBand),
            bands.Translate(route.opening, route.targetBand), route.targetBand);
        return true;
    }

    private static bool CompleteInstant(Projectile __instance) => BandProjectileFlight.CompleteInstantRoute(__instance);

    private static void LocalAim(Verb __instance, ref float? __result)
    {
        if (!__result.HasValue || __instance.Caster is not Building_Turret turret || !CeleTechTurrets.Owns(turret))
            return;
        var target = __instance.CurrentTarget;
        if (!target.IsValid || target.Thing is { Destroyed: true } || target.Thing is Pawn { Dead: true })
            target = ((Vector3)lastBeamEnd.GetValue(__instance)).ToIntVec3();
        if (CeleTechTurrets.Crosses(turret.Map, turret.Position, target, out _))
            __result = CeleTechTurrets.TryOpeningAngle(turret, target, out var angle) ? angle : null;
    }

    private static void End(Scope __state) => active = __state;

    private static void KeepReceiver(ref Thing __result)
    {
        if (active is not { } scope || __result == null)
            return;
        if (scope.Bands.BandOf(__result.Position) == scope.Floor && scope.Verb.Caster is Building_Turret turret &&
            TryScope(turret, scope.Verb, __result, scope.Bands, out var updated))
            active = updated;
        else
            __result = null;
    }

    private static IEnumerable<CodeInstruction> LocalGeometry(IEnumerable<CodeInstruction> instructions)
    {
        var draw = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawPos));
        var pos = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Position));
        var overlay = AccessTools.DeclaredMethod(typeof(MoteMaker), nameof(MoteMaker.MakeInteractionOverlay),
            new[] { typeof(ThingDef), typeof(TargetInfo), typeof(TargetInfo) });
        var update = AccessTools.DeclaredMethod(typeof(MoteDualAttached), nameof(MoteDualAttached.UpdateTargets));
        var random = AccessTools.PropertyGetter(typeof(CellRect), nameof(CellRect.RandomCell));
        var body = instructions.ToList();
        foreach (var op in body)
        {
            string replacement = op.Calls(draw) ? nameof(LocalDraw) : op.Calls(pos) ? nameof(LocalCell) :
                op.Calls(overlay) ? nameof(CreateBeam) : op.Calls(update) ? nameof(UpdateBeam) :
                op.Calls(random) ? nameof(LocalRandomCell) : null;
            if (replacement != null)
                NativePatchContract.Replace(body, op, AccessTools.DeclaredMethod(typeof(CeleTechLaser), replacement));
        }
        return body;
    }

    private static IntVec3 LocalCell(Thing thing) => active is { } scope && scope.Verb.Caster == thing ? scope.Exit : thing.Position;
    private static Vector3 LocalDraw(Thing thing) => active is { } scope && scope.Verb.Caster == thing ?
        scope.Exit.ToVector3Shifted() : thing.DrawPos;

    private static MoteDualAttached CreateBeam(ThingDef def, TargetInfo a, TargetInfo b)
    {
        if (active is { } scope)
        {
            bool reverse = b.Thing == scope.Verb.Caster;
            var target = reverse ? a : b;
            bool approach = target.Cell == scope.Exit;
            var source = approach ? new TargetInfo(scope.Verb.Caster) : new TargetInfo(scope.Exit, target.Map);
            if (approach)
                target = new TargetInfo(scope.Entrance, target.Map);
            (a, b) = reverse ? (target, source) : (source, target);
        }
        return MoteMaker.MakeInteractionOverlay(def, a, b);
    }

    private static void UpdateBeam(MoteDualAttached mote, TargetInfo a, TargetInfo b, Vector3 offsetA, Vector3 offsetB)
    {
        if (active is { } scope)
        {
            if (a.Cell == scope.Exit && b.Cell == scope.Exit)
            {
                var caster = scope.Verb.Caster;
                bool reverse = mote.link1.Target.Thing != caster && mote.link1.Target.Cell != scope.Exit;
                var source = new TargetInfo(caster);
                var end = new TargetInfo(scope.Entrance, caster.Map);
                (a, b) = reverse ? (end, source) : (source, end);
                offsetA = offsetB = Vector3.zero;
            }
            else if (a.IsValid && scope.Bands.BandOf(a.Cell) != scope.Floor ||
                b.IsValid && scope.Bands.BandOf(b.Cell) != scope.Floor)
                return;
            if (mote.Spawned && scope.Bands.BandOf(mote.Position) != scope.Bands.BandOf(a.Cell))
                mote.Position = a.Cell;
        }
        mote.UpdateTargets(a, b, offsetA, offsetB);
    }

    private static IntVec3 LocalRandomCell(ref CellRect rect)
    {
        if (active is not { } scope)
            return rect.RandomCell;
        var local = rect.ClipInsideRect(scope.Bands.RectOfBand(scope.Floor));
        return local.IsEmpty ? scope.Exit : local.RandomCell;
    }

    private static FastInvokeHandler linePawns;
    private static FastInvokeHandler drawInstant;

    private static bool BeginInstant(Projectile __instance, ref Thing hitThing, ref LocalTargetInfo actualHitTarget,
        out Scope __state)
    {
        __state = active;
        if (__instance.Launcher is not Building_Turret turret ||
            !BandProjectileFlight.TryEffectSegments(__instance, out _, out var entry, out var exit,
                knownRelay: CeleTechPayloads.HasReceivingRelay(__instance)) ||
            ABBands.CompOf(__instance.Map) is not { } bands)
            return true;
        var entrance = entry.ToIntVec3();
        var receiver = exit.ToIntVec3();
        int floor = bands.BandOf(receiver);
        int source = bands.BandOf(entrance), upper = Math.Max(source, floor);
        if (!BandDraw.ColumnOpen(__instance.Map, bands, bands.Translate(entrance, upper), upper, Math.Min(source, floor)))
        {
            __instance.Destroy();
            return false;
        }
        if (!actualHitTarget.Cell.InBounds(__instance.Map) || bands.InGutter(actualHitTarget.Cell) ||
            bands.BandOf(actualHitTarget.Cell) != floor)
        {
            actualHitTarget = BandProjectileFlight.AttachedDestination(__instance).ToIntVec3();
            hitThing = null;
        }
        active = new Scope(turret.AttackVerb, bands, entrance, receiver, floor, Instant: true);
        return true;
    }

    private static void LocalInstantOrigin(Thing caster, bool secondOrigin, ref Vector3 originPos)
    {
        if (!secondOrigin && active is { Instant: true } scope && scope.Verb.Caster == caster)
            originPos = scope.Exit.ToVector3Shifted().WithY(originPos.y);
    }

    private static IEnumerable<CodeInstruction> LocalInstantLine(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, typeof(CeleTechLaser),
            AccessTools.DeclaredMethod(CeleTechTurrets.TypeOf("Comp_LaserData_Instant"), "GetNonFriendlyPawnsOnLine"),
            nameof(InstantLine), new CodeInstruction(OpCodes.Ldarg_S, (byte)7));

    private static List<Pawn> InstantLine(ThingComp component, Vector3 start, Vector3 end, Thing caster, bool secondary)
    {
        if (secondary || active is not { Instant: true } scope || scope.Verb.Caster != caster ||
            caster.Position == scope.Entrance)
            return (List<Pawn>)linePawns(component, start, end, caster);
        var approach = (List<Pawn>)linePawns(component, caster.DrawPos, scope.Entrance.ToVector3Shifted(), caster);
        if (approach.Count == 0)
            return (List<Pawn>)linePawns(component, start, end, caster);
        var hits = new List<Pawn>(approach);
        foreach (var pawn in (List<Pawn>)linePawns(component, start, end, caster))
            if (!hits.Contains(pawn))
                hits.Add(pawn);
        return hits;
    }

    private static void SplitInstantVisual(ThingComp __instance, LocalTargetInfo targetPlace, Thing targetThing,
        ref Vector3 originPos, Thing caster, Map map, float offsetX, float offsetY, ref bool secondOrigin, Vector3 fxEnd)
    {
        if (secondOrigin || active is not { Instant: true } scope || scope.Verb.Caster != caster)
            return;
        if (caster.Position != scope.Entrance)
        {
            active = null;
            Rand.PushState();
            try
            {
                drawInstant(__instance, targetPlace, targetThing, caster.DrawPos, caster, map, offsetX, offsetY,
                    false, scope.Entrance.ToVector3Shifted().WithY(fxEnd.y));
            }
            finally
            {
                Rand.PopState();
                active = scope;
            }
        }
        originPos = scope.Exit.ToVector3Shifted().WithY(originPos.y);
        secondOrigin = true;
    }

    internal static void RestrictExplosion(Explosion explosion, List<IntVec3> cells)
    {
        var map = explosion.Map;
        var center = explosion.Position;
        if (active is { } scope && map == scope.Verb.Caster.Map)
            cells.RemoveAll(cell => scope.Bands.InGutter(cell) || scope.Bands.BandOf(cell) != scope.Floor);
        else if (CeleTechTurrets.Owns(explosion.instigator) &&
            CeleTechTurrets.Crosses(map, explosion.instigator.Position, center, out var bands))
        {
            int floor = bands.BandOf(center);
            cells.RemoveAll(cell => bands.InGutter(cell) || bands.BandOf(cell) != floor);
        }
    }
}
