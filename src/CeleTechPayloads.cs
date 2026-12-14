using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility;

internal static class CeleTechPayloads
{
    private sealed record Relay(int Floor, float Spent);
    private static readonly ConditionalWeakTable<Projectile, Relay> relays = new();
    private static Type laser, instant, instantShot;
    private static MethodInfo smartLaunch, curveClock, curvePosition;
    private static FieldInfo previousCurvePosition, nextCurvePosition;
    private static Type smartProjectile, interceptorRocket, interceptorFlak;
    private static MethodInfo piercingTerminal, piercingLaunch, trackingPiercingLaunch;
    private static readonly ConditionalWeakTable<Type, NativePiercing> piercingContracts = new();
    private sealed record NativePiercing(bool Supported);
    private static FastInvokeHandler piercingSweep, piercingCell;
    private delegate bool PiercingHit(Projectile shot, Thing target, out bool destroy, bool shielded);
    private static PiercingHit terminalContact;
    [ThreadStatic] private static Projectile splitting;

    private static readonly AccessTools.FieldRef<Projectile, Vector3> Origin =
        AccessTools.FieldRefAccess<Projectile, Vector3>("origin");
    private static readonly AccessTools.FieldRef<Projectile, Vector3> Destination =
        AccessTools.FieldRefAccess<Projectile, Vector3>("destination");
    private static readonly AccessTools.FieldRef<Projectile, int> Timer =
        AccessTools.FieldRefAccess<Projectile, int>("ticksToImpact");

    internal static void Install(Harmony harmony)
    {
        Type Need(string name) => CeleTechTurrets.TypeOf(name) ?? throw new TypeLoadException(name);
        laser = Need("Verb_Laser_Sustain");
        instant = Need("Verb_LaserShoot");
        instantShot = Need("Projectile_FakeBulletLaser");
        var split = Need("Projectile_Split");
        var pierce = Need("Projectile_Piercing");
        var missile = Need("Projectile_PoiMissile");
        var rocket = interceptorRocket = Need("Projectile_RocketAntiAir");
        var tracking = smartProjectile = Need("Projectile_PoiBullet");
        var xm = Need("Projectile_XM_Re");
        var flak = interceptorFlak = Need("Projectile_CMC_Flak");

        smartLaunch = AccessTools.DeclaredMethod(tracking, nameof(Projectile.Launch), BandProjectileFlight.LaunchArguments);
        var launch = AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.Launch), BandProjectileFlight.LaunchArguments);
        NativePatchContract.RequireCalls(smartLaunch, launch, 1, "Native tracking launch");

        harmony.Patch(AccessTools.DeclaredMethod(split, "Split"), prefix: Hook(nameof(BeginSplit)), finalizer: Hook(nameof(EndSplit)));
        foreach (var type in new[] { tracking, xm, missile, rocket, flak })
            harmony.Patch(AccessTools.DeclaredMethod(type, "Tick"),
                prefix: Hook(type == rocket || type == flak ? nameof(KeepInterceptorOnPlane) : nameof(KeepTargetOnPlane)),
                transpiler: Hook(nameof(KeepDestinationOnPlane)));
        harmony.Patch(AccessTools.DeclaredPropertyGetter(rocket, nameof(Thing.DrawPos)),
            prefix: Hook(nameof(LocalCurvePosition)), postfix: Hook(nameof(KeepSplineOnPlane)));
        foreach (var method in new[] { AccessTools.DeclaredMethod(flak, "TryInterceptFlak"),
            AccessTools.DeclaredMethod(rocket, "TryIntercept"),
            AccessTools.DeclaredMethod(missile, "Impact", new[] { typeof(Thing), typeof(bool) }) })
            harmony.Patch(method, transpiler: Hook(nameof(LocalTerminalEffects)));
        foreach (var method in new[] { AccessTools.DeclaredMethod(flak, "SpawnFlakBurst"),
            AccessTools.DeclaredMethod(rocket, "Impact", new[] { typeof(Thing), typeof(bool) }) })
            harmony.Patch(method, transpiler: Hook(nameof(LocalTerminalDraw)));

        harmony.Patch(AccessTools.DeclaredMethod(tracking, "FindRandCell"), transpiler: Hook(nameof(KeepDestinationOnPlane)));
        harmony.Patch(AccessTools.DeclaredMethod(tracking, "BPos"), prefix: Hook(nameof(DrawTracking)),
            postfix: Hook(nameof(KeepSplineOnPlane)));
        harmony.Patch(AccessTools.DeclaredMethod(xm, "DrawAt"), transpiler: Hook(nameof(TrackingDrawPosition)));
        foreach (var type in new[] { tracking, xm, Need("Projectile_EMPshell") })
            harmony.Patch(AccessTools.DeclaredMethod(type, "UpdateAndDrawTrail"), transpiler: Hook(nameof(LocalTrail)));
        curveClock = AccessTools.DeclaredMethod(missile, "TickInterval", new[] { typeof(int) });
        var explosiveClock = AccessTools.DeclaredMethod(typeof(Projectile_Explosive), "TickInterval", new[] { typeof(int) });
        var body = PatchProcessor.GetOriginalInstructions(curveClock).Where(op => op.opcode != OpCodes.Nop).ToArray();
        NativePatchContract.Require(curveClock, body.Length == 4 && body[0].IsLdarg(0) && body[1].IsLdarg(1) &&
            body[2].opcode == OpCodes.Call && body[2].Calls(explosiveClock) && body[3].opcode == OpCodes.Ret,
            "Curved projectile delegates its clock");
        curvePosition = AccessTools.DeclaredPropertyGetter(missile, nameof(Projectile.ExactPosition));
        previousCurvePosition = AccessTools.DeclaredField(missile, "position2");
        nextCurvePosition = AccessTools.DeclaredField(missile, "position1");
        NativePatchContract.Require(curvePosition, previousCurvePosition?.FieldType == typeof(Vector3) &&
            nextCurvePosition?.FieldType == typeof(Vector3) &&
            PatchProcessor.GetOriginalInstructions(curvePosition).Any(op => op.LoadsField(previousCurvePosition)),
            "Native curve position cache");
        harmony.Patch(curvePosition, prefix: Hook(nameof(LocalCurvePosition)));
        harmony.Patch(AccessTools.DeclaredMethod(missile, "BPos"), prefix: Hook(nameof(DrawTracking)),
            postfix: Hook(nameof(KeepSplineOnPlane)));
        harmony.Patch(AccessTools.DeclaredMethod(missile, "FindNextTarget"), postfix: Hook(nameof(KeepTargetOnPlane)));
        piercingLaunch = AccessTools.DeclaredMethod(pierce, nameof(Projectile.Launch), BandProjectileFlight.LaunchArguments);
        trackingPiercingLaunch = AccessTools.DeclaredMethod(xm, nameof(Projectile.Launch), BandProjectileFlight.LaunchArguments);
        NativePatchContract.RequireCalls(piercingLaunch, launch, 1, "Native piercing launch");
        NativePatchContract.RequireCalls(trackingPiercingLaunch, piercingLaunch, 1, "Native piercing tracking launch");
        piercingTerminal = AccessTools.DeclaredMethod(pierce, "ImpactSomething");
        var sweep = AccessTools.DeclaredMethod(pierce, "CheckCollisionBetween");
        piercingSweep = HarmonyLib.MethodInvoker.GetHandler(sweep);
        piercingCell = HarmonyLib.MethodInvoker.GetHandler(AccessTools.DeclaredMethod(pierce, "CheckCell"));
        harmony.Patch(AccessTools.DeclaredMethod(pierce, "Init"), prefix: Hook(nameof(RebasePiercing)));
        harmony.Patch(AccessTools.DeclaredMethod(pierce, "SetRangeTo"), prefix: Hook(nameof(RemainingPenetrationRange)),
            postfix: Hook(nameof(KeepPiercingOnPlane)), finalizer: Hook(nameof(EndPiercingRange)));
        harmony.Patch(AccessTools.DeclaredMethod(pierce, "Tick"), transpiler: Hook(nameof(NativePiercingTick)));
        harmony.Patch(AccessTools.DeclaredMethod(pierce, "CheckCell"), prefix: Hook(nameof(CheckPiercingCell)));
        harmony.Patch(AccessTools.DeclaredMethod(pierce, "IsDamagable"), transpiler: Hook(nameof(PiercingDistance)));
        var hit = AccessTools.DeclaredMethod(pierce, "TryHitThing");
        var invoke = new DynamicMethod("InvokeNativePiercingContact", typeof(bool),
            new[] { typeof(Projectile), typeof(Thing), typeof(bool).MakeByRefType(), typeof(bool) },
            hit.DeclaringType, skipVisibility: true);
        var il = invoke.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, hit.DeclaringType);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Call, hit);
        il.Emit(OpCodes.Ret);
        terminalContact = (PiercingHit)invoke.CreateDelegate(typeof(PiercingHit));
        harmony.Patch(piercingTerminal, transpiler: Hook(nameof(LocalPiercingTerminal)));

    }

    internal static void InstallProjectileArt()
    {
        try
        {
            var art = CeleTechTurrets.TypeOf("CompAnimatedDraw_Projectile");
            var draw = AccessTools.DeclaredMethod(art, nameof(ThingComp.PostDraw));
            new Harmony(CeleTechTurrets.Owner + ".projectile-art").Patch(draw, transpiler: Hook(nameof(LocalDrawDelay)));
        }
        catch (Exception error)
        {
            IntegrationStatus.NoteFailure("CeleTech turrets", "short projectile animation", error);
        }
    }

    private static IEnumerable<CodeInstruction> LocalDrawDelay(IEnumerable<CodeInstruction> code, MethodBase original)
    {
        var spawned = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.TickSpawned));
        var body = code.ToList();
        var read = body.Single(op => op.Calls(spawned));
        int index = body.IndexOf(read);
        NativePatchContract.Require(original, index > 0 && index + 2 < body.Count && body[index - 1].IsLdloc() &&
            body[index + 1].opcode == OpCodes.Sub && body[index + 2].LoadsConstant(5), "Native projectile art delay");
        var shot = body[index - 1];
        NativePatchContract.Replace(body, body[index + 2],
            AccessTools.DeclaredMethod(typeof(BandProjectileFlight), nameof(BandProjectileFlight.VisibleFlightDelay)),
            new CodeInstruction(OpCodes.Ldc_I4_5), new CodeInstruction(shot.opcode, shot.operand));
        return body;
    }

    private static HarmonyMethod Hook(string name) => new(typeof(CeleTechPayloads), name);
    internal static bool UsesNativeContacts(Type type) => piercingTerminal?.DeclaringType.IsAssignableFrom(type) == true &&
        piercingContracts.GetValue(type, static candidate =>
        {
            var terminal = AccessTools.Method(candidate, "ImpactSomething");
            var launch = AccessTools.Method(candidate, nameof(Projectile.Launch), BandProjectileFlight.LaunchArguments);
            return new NativePiercing(terminal?.DeclaringType == piercingTerminal.DeclaringType &&
                (launch?.DeclaringType == piercingLaunch.DeclaringType ||
                 launch?.DeclaringType == trackingPiercingLaunch.DeclaringType));
        }).Supported;

    internal static void CheckNativeContacts(Projectile shot, Vector3 start, Vector3 end) =>
        piercingSweep(shot, start, end);

    internal static bool UsesNativeTracking(MethodInfo launch) =>
        launch != null && launch == smartLaunch;

    internal static bool UsesSharedFlightClock(MethodInfo clock, MethodInfo position) =>
        clock != null && position != null && clock == curveClock && position == curvePosition;

    private static bool LocalCurvePosition(Projectile __instance, ref Vector3 __result)
    {
        if (!BandProjectileFlight.TrySegment(__instance, out _, out _, out var current))
            return true;
        __result = current;
        return false;
    }

    internal static bool IsInstant(Verb verb) => instant?.IsInstanceOfType(verb) == true;

    internal static bool IsInstant(Projectile shot) => instantShot?.IsInstanceOfType(shot) == true;

    internal static bool HasReceivingRelay(Projectile shot) => relays.TryGetValue(shot, out _);

    internal static bool Accepts(Verb verb) => verb?.GetType() == laser ||
        verb is Verb_LaunchProjectile shot && shot.Projectile is { projectile: { } properties, thingClass: { } type } &&
        properties.SpeedTilesPerTick > 0f && (instantShot?.IsAssignableFrom(type) == true ||
            BandProjectileFlight.HasNativeTrajectory(type));

    private static void BeginSplit(Projectile __instance, out Projectile __state)
    {
        __state = splitting;
        if (BandProjectileFlight.Carries(__instance))
            splitting = __instance;
    }

    private static void EndSplit(Projectile __state) => splitting = __state;

    internal static bool Prepare(Projectile shot, Thing launcher, IntVec3 from, LocalTargetInfo target,
        LocalTargetInfo intended, ABBandMap bands, out ABShotSolution route)
    {
        route = default;
        if (!IsInstant(shot) && !BandProjectileFlight.Supported(shot) &&
            (shot.def.projectile?.flyOverhead != true || !BandProjectileFlight.HasNativeTrajectory(shot.GetType())))
            return false;
        if (splitting is { } parent && parent.Launcher == launcher)
            return BandProjectileFlight.TryInheritShaft(parent, from, target.Cell, bands, out route);
        if (launcher is not Building_Turret turret)
            return false;
        var verb = turret.AttackVerb;
        var aim = intended.IsValid ? intended : target;
        if (bands.BandOf(target.Cell) != bands.BandOf(aim.Cell) ||
            !CeleTechTurrets.TryAttackRoute(turret, verb, aim, bands, out route))
            return false;

        // A miss still uses the shaft chosen for the native intended target.
        return target.Cell.InBounds(turret.Map) && !bands.InGutter(target.Cell);
    }

    private static bool OnPlane(Projectile shot, Relay state, IntVec3 cell) =>
        ABBands.CompOf(shot.Map) is { } bands && cell.InBounds(shot.Map) && !bands.InGutter(cell) &&
        bands.BandOf(cell) == state.Floor;

    private static void KeepTargetOnPlane(Projectile __instance)
    {
        if (curveClock?.DeclaringType.IsInstanceOfType(__instance) == true &&
            BandProjectileFlight.CanSteer(__instance, __instance.Position, out _) &&
            BandProjectileFlight.HandOffSteering(__instance))
        {
            // The original Tick updates the emitter before it samples the receiving curve.
            var start = Origin(__instance);
            previousCurvePosition.SetValue(__instance, start);
            nextCurvePosition.SetValue(__instance, start);
        }
        if (!__instance.intendedTarget.IsValid)
            return;
        var cell = __instance.intendedTarget.Cell;
        if (relays.TryGetValue(__instance, out var state) ? !OnPlane(__instance, state, cell) :
            BandProjectileFlight.Carries(__instance) && !BandProjectileFlight.IsReceivingCell(__instance, cell))
            __instance.intendedTarget = LocalTargetInfo.Invalid;
    }

    private static bool KeepInterceptorOnPlane(Projectile __instance)
    {
        if (BandProjectileFlight.Carries(__instance))
        {
            if (!BandProjectileFlight.CanSteer(__instance, __instance.Position, out _))
                return false;
            BandProjectileFlight.HandOffSteering(__instance);
            if (__instance.usedTarget.HasThing &&
                !BandProjectileFlight.IsReceivingCell(__instance, __instance.usedTarget.Cell))
                __instance.usedTarget = LocalTargetInfo.Invalid;
        }
        KeepTargetOnPlane(__instance);
        return true;
    }

    private static IEnumerable<CodeInstruction> LocalRadialCells(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, typeof(CeleTechPayloads),
            AccessTools.DeclaredMethod(typeof(GenRadial), nameof(GenRadial.RadialCellsAround),
                new[] { typeof(IntVec3), typeof(float), typeof(bool) }),
            nameof(LocalCells), new CodeInstruction(OpCodes.Ldarg_0));

    private static IEnumerable<IntVec3> LocalCells(IntVec3 center, float radius, bool includeCenter, Projectile shot)
    {
        var cells = GenRadial.RadialCellsAround(center, radius, includeCenter);
        if (!BandProjectileFlight.Carries(shot) && !relays.TryGetValue(shot, out _))
            return cells;
        var bands = ABBands.CompOf(shot.Map);
        return bands == null ? cells : cells.Where(cell => !bands.InGutter(cell) &&
            bands.BandOf(cell) == bands.BandOf(center));
    }

    private static IEnumerable<CodeInstruction> LocalTerminalEffects(IEnumerable<CodeInstruction> code) =>
        LocalTerminalDraw(LocalRadialCells(code));

    private static IEnumerable<CodeInstruction> LocalTerminalDraw(IEnumerable<CodeInstruction> code)
    {
        var body = code.ToList();
        var draw = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawPos));
        var reads = Enumerable.Range(1, body.Count - 1)
            .Where(i => body[i - 1].IsLdarg(0) && body[i].Calls(draw)).Select(i => body[i]).ToArray();
        NativePatchContract.Require(draw, reads.Length is 1 or 2, "Native projectile terminal origin reads");
        foreach (var read in reads)
            NativePatchContract.Replace(body, read,
                AccessTools.DeclaredMethod(typeof(BandProjectileFlight), nameof(BandProjectileFlight.ImpactDrawPosition)));
        return body;
    }

    private static IEnumerable<CodeInstruction> KeepDestinationOnPlane(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var field = AccessTools.DeclaredField(typeof(Projectile), "destination");
        var body = instructions.ToList();
        var writes = body.Where(op => op.StoresField(field)).ToArray();
        NativePatchContract.Require(original, writes.Length == (original.DeclaringType.Name == "Projectile_CMC_Flak" ? 2 : 1),
            "Native target tracking destination assignment");
        foreach (var write in writes)
            NativePatchContract.Replace(body, write, AccessTools.DeclaredMethod(typeof(CeleTechPayloads), nameof(SetDestination)));
        return body;
    }

    private static void SetDestination(Projectile shot, Vector3 value)
    {
        if (BandProjectileFlight.UpdateTrackingDestination(shot, value))
            return;
        if (!relays.TryGetValue(shot, out var state) || OnPlane(shot, state, value.ToIntVec3()))
            Destination(shot) = value;
    }

    private static bool DrawTracking(Projectile __instance, float __0, ref Vector3 __result) =>
        BandProjectileFlight.SampleDrawTrajectory(__instance, __0, ref __result);

    private static IEnumerable<CodeInstruction> TrackingDrawPosition(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var field = AccessTools.DeclaredField(original.DeclaringType, "lastposition");
        var body = instructions.ToList();
        var site = body.Single(op => op.LoadsField(field));
        NativePatchContract.Replace(body, site, AccessTools.DeclaredMethod(typeof(CeleTechPayloads), nameof(TrackingMeshPosition)),
            new CodeInstruction(OpCodes.Ldflda, field), new CodeInstruction(OpCodes.Ldarg_0));
        return body;
    }

    private static Vector3 TrackingMeshPosition(ref Vector3 original, Projectile shot) =>
        BandProjectileFlight.Carries(shot) ? shot.ExactPosition : original;

    private static IEnumerable<CodeInstruction> LocalTrail(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, typeof(CeleTechPayloads),
            AccessTools.DeclaredMethod(typeof(GenDraw), nameof(GenDraw.DrawLineBetween),
                new[] { typeof(Vector3), typeof(Vector3), typeof(Material), typeof(float) }),
            nameof(DrawTrail), new CodeInstruction(OpCodes.Ldarg_0));

    private static void DrawTrail(Vector3 start, Vector3 end, Material material, float width, Projectile shot)
    {
        if (!BandProjectileFlight.Carries(shot) || ABBands.CompOf(shot.Map) is not { } bands ||
            bands.BandOf(start.ToIntVec3()) == bands.BandOf(end.ToIntVec3()))
            GenDraw.DrawLineBetween(start, end, material, width);
    }

    private static void KeepSplineOnPlane(Projectile __instance, ref Vector3 __result)
    {
        if (ABBands.CompOf(__instance.Map) is not { } bands)
            return;
        var floor = relays.TryGetValue(__instance, out var state) ? state.Floor :
            BandProjectileFlight.ReceivingBand(__instance);
        if (floor is not int receiver || bands.BandOf(__instance.Position) != receiver)
            return;
        var rect = bands.RectOfBand(receiver);
        __result.x = Mathf.Clamp(__result.x, rect.minX + 0.001f, rect.maxX + 0.999f);
        __result.z = Mathf.Clamp(__result.z, rect.minZ + 0.001f, rect.maxZ + 0.999f);
    }

    private static bool RebasePiercing(Projectile __instance, ref Vector3 __1)
    {
        if (__instance.Destroyed)
            return false;
        if (relays.TryGetValue(__instance, out _))
            __1 = Origin(__instance);
        return true;
    }

    private static void RemainingPenetrationRange(Projectile __instance, ref float __0, out Vector3? __state)
    {
        __state = BandProjectileFlight.BeginLocalRangeExtension(__instance, ref __0);
        if (relays.TryGetValue(__instance, out var state))
            __0 = Math.Max(0f, __0 - state.Spent);
    }

    private static void EndPiercingRange(Projectile __instance, Vector3? __state, Exception __exception)
    {
        if (__exception != null)
            BandProjectileFlight.EndRangeExtension(__instance, __state, false);
    }

    private static void KeepPiercingOnPlane(Projectile __instance, Vector3? __state)
    {
        BandProjectileFlight.EndRangeExtension(__instance, __state, true);
        if (!relays.TryGetValue(__instance, out var state) ||
            OnPlane(__instance, state, Destination(__instance).ToIntVec3()))
            return;
        var start = Origin(__instance);
        var end = Destination(__instance);
        // Keep the stock line direction and stop at its last cell on the receiving floor.
        var last = GenSight.LastPointOnLineOfSight(start.ToIntVec3(), end.ToIntVec3(),
            cell => OnPlane(__instance, state, cell), false);
        Destination(__instance) = last.IsValid ? last.ToVector3Shifted() : start;
        Timer(__instance) = Math.Max(1, Mathf.CeilToInt((Destination(__instance) - start).MagnitudeHorizontal() / __instance.def.projectile.SpeedTilesPerTick));
    }

    private static bool CheckPiercingCell(Projectile __instance, IntVec3 __0, ref bool __result)
    {
        if (!relays.TryGetValue(__instance, out var state) || OnPlane(__instance, state, __0))
        {
            BandProjectileFlight.SetNativeContactPosition(__instance, __0);
            return true;
        }
        __result = true;
        return false;
    }

    private static IEnumerable<CodeInstruction> NativePiercingTick(IEnumerable<CodeInstruction> instructions)
    {
        var body = instructions.ToList();
        var native = AccessTools.DeclaredMethod(piercingTerminal.DeclaringType, "CheckCollisionBetween");
        var cell = AccessTools.DeclaredMethod(piercingTerminal.DeclaringType, "CheckCell");
        NativePatchContract.Replace(body, body.Single(op => op.Calls(native)),
            AccessTools.DeclaredMethod(typeof(CeleTechPayloads), nameof(CheckLocalNativeSweep)));
        NativePatchContract.Replace(body, body.Single(op => op.Calls(cell)),
            AccessTools.DeclaredMethod(typeof(CeleTechPayloads), nameof(CheckLocalNativeCell)));
        return body;
    }

    private static void CheckLocalNativeSweep(Projectile shot, Vector3 start, Vector3 end)
    {
        if (!BandProjectileFlight.Carries(shot))
            CheckNativeContacts(shot, start, end);
    }

    private static bool CheckLocalNativeCell(Projectile shot, IntVec3 cell) =>
        !BandProjectileFlight.Carries(shot) && (bool)piercingCell(shot, cell);

    private static IEnumerable<CodeInstruction> PiercingDistance(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, typeof(CeleTechPayloads),
            AccessTools.DeclaredMethod(typeof(IntVec3Utility), nameof(IntVec3Utility.DistanceToSquared),
                new[] { typeof(IntVec3), typeof(IntVec3) }), nameof(PiercingDistanceSquared), new CodeInstruction(OpCodes.Ldarg_0));

    private static int PiercingDistanceSquared(IntVec3 cell, IntVec3 initial, Projectile shot)
    {
        if (!BandProjectileFlight.Carries(shot))
            return cell.DistanceToSquared(initial);
        float distance = BandProjectileFlight.NativeContactDistance(shot, cell, initial);
        return Mathf.RoundToInt(distance * distance);
    }

    private static IEnumerable<CodeInstruction> LocalPiercingTerminal(IEnumerable<CodeInstruction> code) =>
        NativePatchContract.ReplaceCall(code, typeof(CeleTechPayloads),
            AccessTools.DeclaredMethod(piercingTerminal.DeclaringType, "TryHitThing"), nameof(PiercingTerminalContact));

    private static bool PiercingTerminalContact(Projectile shot, Thing target, out bool destroy, bool shielded)
    {
        destroy = false;
        return (!BandProjectileFlight.Carries(shot) || target.OccupiedRect().Contains(shot.Position)) &&
            terminalContact(shot, target, out destroy, shielded);
    }

    internal static void Expose(Projectile shot)
    {
        if (!IsInstant(shot) && !UsesNativeContacts(shot.GetType()) &&
            smartProjectile?.IsInstanceOfType(shot) != true && interceptorRocket?.IsInstanceOfType(shot) != true &&
            interceptorFlak?.IsInstanceOfType(shot) != true && shot.def?.projectile?.flyOverhead != true)
            return;
        var existing = relays.TryGetValue(shot, out var state);
        int floor = existing ? state.Floor : -1;
        float spent = existing ? state.Spent : 0f;
        Scribe_Values.Look(ref floor, "aasbext_celetechRelayFloor", -1);
        Scribe_Values.Look(ref spent, "aasbext_celetechRelaySpent", 0f);
        if (Scribe.mode == LoadSaveMode.LoadingVars && floor >= 0)
        {
            relays.Remove(shot);
            relays.Add(shot, new Relay(floor, spent));
        }
    }
}
