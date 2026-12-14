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

// Keep a single native Projectile, its original launch, and its own terminal Impact.
internal static class BandProjectileFlight
{
    private sealed class Route
    {
        internal Vector3 Start, Entrance, Exit, End;
        internal int SourceBand, TargetBand, Slot, Ticks, PreviousTicks;
        internal float Inbound, Vertical, Total;
        internal Vector3? Checking, Finished;
        internal bool NativeSteering;

        internal float Progress(int remaining) => Total * Mathf.Clamp01(1f - (float)remaining / Ticks);

        internal Vector3 Position(float distance)
        {
            if (distance < Inbound)
                return Vector3.Lerp(Start, Entrance, distance / Inbound);
            if (distance >= Inbound + Vertical)
                return Vector3.Lerp(Exit, End, (distance - Inbound - Vertical) / Mathf.Max(0.001f, Total - Inbound - Vertical));
            int floors = Mathf.FloorToInt((distance - Inbound) / FloorTravel);
            return Entrance + new Vector3(0f, 0f, floors * Math.Sign(TargetBand - SourceBand) * Slot);
        }
    }

    internal const float FloorTravel = 3f; // The installed AASB2 solver's per-level range charge.
    private const string Original = "astryl.asabovesobelow";
    private static readonly ConditionalWeakTable<Projectile, Route> flights = new();
    private static readonly ConditionalWeakTable<Type, object> unsupported = new();
    private static readonly ConditionalWeakTable<Type, object> supported = new();
    [ThreadStatic] private static Projectile submitting, launching;
    [ThreadStatic] private static ShotImpact impacting;
    private record struct ShotImpact(Projectile Shot, Map Map, IntVec3 Cell);
    private record struct TerminalImpact(ShotImpact Previous, Route Route, Vector3 Origin, Vector3 Local);
    internal static Projectile CurrentImpact => impacting.Shot;
    internal static bool IsLaunching(Projectile shot) => shot == launching;
    private static readonly AccessTools.FieldRef<Projectile, Vector3> Origin = AccessTools.FieldRefAccess<Projectile, Vector3>("origin");
    private static readonly AccessTools.FieldRef<Projectile, Vector3> Destination = AccessTools.FieldRefAccess<Projectile, Vector3>("destination");
    private static readonly AccessTools.FieldRef<Projectile, int> Remaining = AccessTools.FieldRefAccess<Projectile, int>("ticksToImpact");
    private static readonly AccessTools.FieldRef<Projectile, int> Lifetime = AccessTools.FieldRefAccess<Projectile, int>("lifetime");
    private static readonly System.Reflection.MethodInfo Step = AccessTools.DeclaredMethod(typeof(Projectile), "CheckForFreeInterceptBetween");
    private static readonly Func<Projectile, Vector3, Vector3, bool> Intercepts =
        Step.CreateDelegate<Func<Projectile, Vector3, Vector3, bool>>();
    private static readonly System.Reflection.MethodInfo ImpactMethod = AccessTools.DeclaredMethod(typeof(Projectile), "Impact");
    private static readonly Action<Projectile, Thing, bool> Impact = ImpactMethod.CreateDelegate<Action<Projectile, Thing, bool>>();
    internal static readonly Type[] LaunchArguments =
    {
        typeof(Thing), typeof(Vector3), typeof(LocalTargetInfo), typeof(LocalTargetInfo),
        typeof(ProjectileHitFlags), typeof(bool), typeof(Thing), typeof(ThingDef)
    };

    internal static string Failure { get; private set; }
    internal static bool Ready { get; private set; }
    private static int launches, crosses, ended, closed;
    internal static bool Enabled => CompatibilityStatus.FloorSettings?.EnableProjectileFlight == true;
    internal static string Status => $"enabled={Enabled}, registered={Ready}, launches={launches}, crossings={crosses}, impacts={ended}, closed={closed}; {ABCombatRelay.CounterReport()}";


    internal static void Install()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projectile-flight");
        try
        {
            Ready = false;
            Failure = null;
            var launch = AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.Launch), LaunchArguments);
            if (Harmony.GetPatchInfo(launch)?.Owners.Contains(Original) != true)
                throw new InvalidOperationException("The native AASB2 relay was not registered.");
            var tick = AccessTools.DeclaredMethod(typeof(Projectile), "TickInterval");
            NativePatchContract.RequireCalls(tick, Step, 1, "Native projectile collision step");
            var stepStart = Hook(nameof(PrepareStep));
            stepStart.priority = Priority.Last;
            harmony.Patch(tick, prefix: stepStart, transpiler: Hook(nameof(SplitCollisionStep)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(Projectile), "ExactPosition"), postfix: Hook(nameof(PhysicalPosition)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(Projectile), "StartingTicksToImpact"), postfix: Hook(nameof(UseFlightClock)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(Projectile), "ExactRotation"), postfix: Hook(nameof(PhysicalRotation)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(Projectile), "ArcHeightFactor"), postfix: Hook(nameof(PhysicalArcHeight)));
            harmony.Patch(AccessTools.PropertyGetter(typeof(Projectile), "DistanceCoveredFractionArc"), postfix: Hook(nameof(FinishedArc)));
            var floorHit = Hook(nameof(KeepHitOnFloor));
            floorHit.priority = Priority.Last;
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Projectile), "CanHit"), postfix: floorHit);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Projectile), "ImpactSomething"),
                prefix: Hook(nameof(PrepareTerminalImpact)), postfix: Hook(nameof(FinishAtTarget)),
                finalizer: Hook(nameof(EndImpact)));
            var impactHook = Hook(nameof(ImpactOnRoute));
            impactHook.priority = Priority.Last;
            harmony.Patch(Step, transpiler: impactHook);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Projectile), "CheckForFreeIntercept"),
                prefix: Hook(nameof(CheckCell)), transpiler: impactHook);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.ExposeData)), postfix: Hook(nameof(ExposeFlight)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ABCombatRelay), "Register"), prefix: Hook(nameof(KeepNativeRelay)));
            var first = Hook(nameof(BeforeLaunch));
            first.before = new[] { Original };
            first.after = new[] { "AOBA.DMS", "saintwacko.MountedWeapons", "SandWormLib" };
            var last = Hook(nameof(AfterLaunch));
            last.priority = Priority.Last;
            last.after = new[] { Original, "AOBA.DMS", "OskarPotocki.VEF", "font.mountpassengers" };
            harmony.Patch(launch, prefix: first, postfix: last, finalizer: Hook(nameof(EndLaunch)));
            Ready = true;
            InstallAccuracy();
            BandWildMiss.Install();
            InstallShotReportDistance();
            BandProjectileEffects.Install();
            BandProjectileHoming.Install();
            InstallTrajectorySamples();
            if (BandProjectileFront.Front != null)
                BandProjectileFront.Install();
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            Failure = error.GetBaseException().Message;
            IntegrationStatus.NoteFailure("Projectile flight", "native launch and collision", error);
        }
    }

    private static void InstallAccuracy()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projectile-accuracy");
        try
        {
            var verb = AccessTools.DeclaredMethod(typeof(Verb_LaunchProjectile), "TryCastShot");
            var terminal = AccessTools.DeclaredMethod(typeof(Projectile), "ImpactSomething");
            var forced = Hook(nameof(UseLocalMissDistance));
            var posture = Hook(nameof(UsePhysicalPostureDistance));
            forced.priority = posture.priority = Priority.Last;
            harmony.Patch(verb, transpiler: forced);
            harmony.Patch(terminal, transpiler: posture);
            InstallOverrideAccuracy(forced);
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Projectile accuracy", "native range consumers", error);
        }
    }

    private static void InstallOverrideAccuracy(HarmonyMethod forced)
    {
        var adjust = AccessTools.DeclaredMethod(typeof(VerbUtility), nameof(VerbUtility.CalculateAdjustedForcedMiss));
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projectile-verb-accuracy");
        foreach (var type in GenTypes.AllSubclasses(typeof(Verb_LaunchProjectile)))
        {
            MethodInfo body = null;
            try
            {
                body = AccessTools.DeclaredMethod(type, "TryCastShot", Type.EmptyTypes);
                if (body?.GetMethodBody() == null)
                    continue;
                var code = PatchProcessor.GetOriginalInstructions(body);
                if (code.Count(op => op.Calls(adjust)) == 1 && code.Any(op => op.Calls(AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.Launch), LaunchArguments))))
                    harmony.Patch(body, transpiler: forced);
            }
            catch (Exception error)
            {
                IntegrationStatus.NoteFailure("Projectile accuracy", body?.ToString() ?? type.FullName, error);
            }
        }
    }

    private static void InstallShotReportDistance()
    {
        var report = AccessTools.DeclaredMethod(typeof(ShotReport), nameof(ShotReport.HitReportFor));
        try
        {
            var distance = Hook(nameof(UsePhysicalReportDistance));
            distance.priority = Priority.Last;
            new Harmony(CompatibilityStatus.HarmonyId + ".projectile-shot-report").Patch(report, transpiler: distance);
        }
        catch (Exception error)
        {
            IntegrationStatus.NoteFailure("Projectile accuracy", nameof(ShotReport.HitReportFor), error);
        }
    }

    private static IEnumerable<CodeInstruction> UsePhysicalReportDistance(IEnumerable<CodeInstruction> instructions)
    {
        var body = instructions.ToList();
        var length = AccessTools.PropertyGetter(typeof(IntVec3), nameof(IntVec3.LengthHorizontal));
        var distance = AccessTools.DeclaredField(typeof(ShotReport), "distance");
        var site = body.Single(op => op.Calls(length));
        int index = body.IndexOf(site);
        NativePatchContract.Require(length, distance != null && index + 1 < body.Count && body[index + 1].StoresField(distance),
            "Native shot report distance");
        NativePatchContract.Replace(body, site, AccessTools.DeclaredMethod(typeof(BandProjectileFlight), nameof(ReportDistance)),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_2));
        return body;
    }

    private static float ReportDistance(ref IntVec3 delta, Thing caster, Verb verb, LocalTargetInfo target) =>
        TryAccuracyDistance(caster, verb, target, out float distance) ? distance : delta.LengthHorizontal;

    private static bool TryAccuracyDistance(Thing caster, Verb verb, LocalTargetInfo target, out float distance)
    {
        distance = 0f;
        if (!Ready || !Enabled || !ABCombatV2.Enabled || verb is not Verb_LaunchProjectile || verb.verbProps == null ||
            caster?.Map is not Map map || !target.IsValid || !target.Cell.InBounds(map) ||
            ABBands.CompOf(map) is not { Banded: true } bands)
            return false;

        var from = caster.Position;
        var to = target.Cell;
        int source = bands.BandOf(from), receiving = bands.BandOf(to);
        if (source == receiving || bands.InGutter(from) || bands.InGutter(to))
            return false;

        ABShotSolution route;
        bool solved = caster is Building_Turret turret && CeleTechTurrets.Owns(turret)
            ? CeleTechTurrets.TryRoute(verb, from, target, bands, out route)
            : ABCombatV2.TrySolve(verb, from, target, out route, ignoreRange: true);
        if (!solved)
            return false;

        distance = route.overhead || !route.opening.IsValid ? route.distance :
            (bands.Translate(route.opening, source) - from).LengthHorizontal +
            (to - bands.Translate(route.opening, receiving)).LengthHorizontal +
            Math.Abs(source - receiving) * FloorTravel;
        return true;
    }

    private static IEnumerable<CodeInstruction> UseLocalMissDistance(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, typeof(BandProjectileFlight),
            AccessTools.DeclaredMethod(typeof(VerbUtility), nameof(VerbUtility.CalculateAdjustedForcedMiss)),
            nameof(ForcedMiss), new CodeInstruction(OpCodes.Ldarg_0));

    private static float ForcedMiss(float radius, IntVec3 delta, Verb_LaunchProjectile verb)
    {
        var caster = verb.Caster;
        var target = verb.CurrentTarget;
        // The native helper compares against whole-cell range thresholds.
        if (TryAccuracyDistance(caster, verb, target, out float distance))
            return VerbUtility.CalculateAdjustedForcedMiss(radius, new IntVec3(Mathf.FloorToInt(distance), 0, 0));
        var bands = ABBands.CompOf(caster?.Map);
        if (Ready && Enabled && ABCombatV2.Enabled &&
            bands?.Banded == true && target.IsValid &&
            !bands.InGutter(caster.Position) && !bands.InGutter(target.Cell) &&
            bands.BandOf(caster.Position) != bands.BandOf(target.Cell))
            delta = bands.Translate(target.Cell, bands.BandOf(caster.Position)) - caster.Position;
        return VerbUtility.CalculateAdjustedForcedMiss(radius, delta);
    }

    private static IEnumerable<CodeInstruction> UsePhysicalPostureDistance(IEnumerable<CodeInstruction> instructions)
    {
        var body = instructions.ToList();
        var magnitude = AccessTools.DeclaredMethod(typeof(GenGeo), nameof(GenGeo.MagnitudeHorizontalSquared), new[] { typeof(Vector3) });
        var sites = body.Where(instruction => instruction.Calls(magnitude)).ToArray();
        if (sites.Length != 2)
            throw new InvalidOperationException("Native projectile posture-distance consumers changed.");
        foreach (var site in sites)
            NativePatchContract.Replace(body, site, AccessTools.DeclaredMethod(typeof(BandProjectileFlight), nameof(PostureDistance)),
                new CodeInstruction(OpCodes.Ldarg_0));
        return body;
    }

    private static float PostureDistance(Vector3 delta, Projectile shot) =>
        TryFlight(shot, out var route) ? route.Total * route.Total : delta.MagnitudeHorizontalSquared();

    private static HarmonyMethod Hook(string name) => new(typeof(BandProjectileFlight), name);
    private record struct LaunchState(Projectile Previous, Projectile PreviousLaunch, Vector3 Start, ABShotSolution Plan, Route PriorRoute, bool Cancelled = false);

    private static bool BeforeLaunch(Projectile __instance, Thing launcher, ref Vector3 origin, LocalTargetInfo usedTarget,
        LocalTargetInfo intendedTarget, Thing equipment, out LaunchState __state)
    {
        PrepareChildOrigin(__instance, launcher, ref origin, usedTarget);
        var previousLaunch = launching;
        launching = __instance;
        TryFlight(__instance, out var previousRoute);
        __state = new LaunchState(submitting, previousLaunch, origin, default, previousRoute);
        if (!Ready || !Enabled || !ABCombatV2.Enabled ||
            !__instance.Spawned || launcher?.Map is not Map map || __instance.Map != map ||
            ABBands.CompOf(map) is not { Banded: true } bands || !usedTarget.IsValid)
            return true;
        var start = origin.ToIntVec3();
        var end = usedTarget.Cell;
        int source = bands.BandOf(start), target = bands.BandOf(end);
        if (source == target)
            return true;

        ABShotSolution plan;
        if (CeleTechTurrets.UsesPayloadRoute(launcher, __instance))
        {
            if (!CeleTechPayloads.Prepare(__instance, launcher, start, usedTarget, intendedTarget, bands, out plan))
                return CancelLaunch(__instance, origin, ref __state);
        }
        else if (!(Supported(__instance) || RoutedAttachedMotes.UsesInstantBeam(__instance)) ||
            !start.InBounds(map) || !end.InBounds(map) ||
            bands.InGutter(start) || bands.InGutter(end) ||
            !ABCombatRelay.TryTakeSolution(end, source, target, out plan) || plan.overhead || !plan.opening.IsValid)
            return true;

        if (!BandDraw.ColumnOpen(map, bands, plan.opening, Math.Max(source, target), Math.Min(source, target)))
        {
            closed++;
            return CancelLaunch(__instance, origin, ref __state);
        }

        // A stock Verb spawns on ShootLine.Source but supplies caster.DrawPos to
        // Launch. Keep a verified lean source without changing the route or the aim.
        var launchSource = __instance.Position;
        var caster = equipment as Building_Turret ?? launcher;
        if (impacting.Shot == null && start == caster.Position && launchSource != start &&
            launchSource.InBounds(map) && !bands.InGutter(launchSource) && bands.BandOf(launchSource) == source &&
            launchSource.InHorDistOf(start, 1.5f) &&
            (BandWildMiss.MatchesPending(caster, end) || intendedTarget.IsValid &&
                BandWildMiss.MatchesPending(caster, intendedTarget.Cell)))
        {
            var center = launchSource.ToVector3Shifted();
            origin = new Vector3(center.x, origin.y, center.z);
        }
        __state = new LaunchState(submitting, previousLaunch, origin, plan, previousRoute);
        submitting = __instance;
        return true;
    }

    private static bool CancelLaunch(Projectile shot, Vector3 origin, ref LaunchState state)
    {
        // Harmony runs postfixes even when a prefix skips Launch. Keep a valid map and
        // a zero-length trajectory until those postfixes have finished.
        Origin(shot) = Destination(shot) = origin;
        state = state with { Cancelled = true };
        return false;
    }

    private static void PrepareChildOrigin(Projectile shot, Thing launcher, ref Vector3 origin, LocalTargetInfo target)
    {
        if (impacting is not { Shot: { } parent } || shot == parent || !shot.Spawned ||
            launcher != parent && launcher != parent.Launcher || !target.IsValid ||
            ABBands.CompOf(shot.Map) is not { Banded: true } bands || shot.Map != impacting.Map)
            return;
        var spawn = shot.Position;
        int floor = bands.BandOf(spawn);
        if (bands.BandOf(target.Cell) == floor && bands.BandOf(origin.ToIntVec3()) != floor &&
            !bands.InGutter(spawn) && spawn.DistanceToSquared(impacting.Cell) <= 2)
            origin = AtFlightAltitude(shot, spawn);
    }

    internal static bool Supported(Projectile shot)
    {
        var properties = shot.def.projectile;
        if (properties == null || properties.flyOverhead || !(properties.SpeedTilesPerTick > 0f) ||
            BandProjectileHoming.Component != null && shot.AllComps.Any(comp =>
                BandProjectileHoming.Component.IsInstanceOfType(comp) && !BandProjectileHoming.Supports(comp)))
            return false;
        if (IsFront(shot))
            return BandProjectileFront.Supports(shot.def);
        return HasNativeTrajectory(shot.GetType()) || BandProjectileEffects.Supports(shot);
    }

    internal static bool HasNativeTrajectory(Type type)
    {
        if (supported.TryGetValue(type, out _))
            return true;
        if (unsupported.TryGetValue(type, out _))
            return false;
        var clock = AccessTools.Method(type, "TickInterval", new[] { typeof(int) });
        var position = AccessTools.PropertyGetter(type, "ExactPosition");
        bool native = UsesNativeLaunch(type) &&
            (position?.DeclaringType == typeof(Projectile) &&
                (clock?.DeclaringType == typeof(Projectile) || clock?.DeclaringType == typeof(Projectile_Explosive)) ||
             CeleTechPayloads.UsesSharedFlightClock(clock, position)) &&
            (AccessTools.Method(type, "ImpactSomething")?.DeclaringType == typeof(Projectile) ||
             CeleTechPayloads.UsesNativeContacts(type)) &&
            type.Namespace?.StartsWith("CombatExtended", StringComparison.OrdinalIgnoreCase) != true;
        (native ? supported : unsupported).GetOrCreateValue(type);
        return native;
    }

    private static bool UsesNativeLaunch(Type type)
    {
        var launch = AccessTools.Method(type, nameof(Projectile.Launch), LaunchArguments);
        var original = AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.Launch), LaunchArguments);
        if (launch?.DeclaringType == typeof(Projectile) || CeleTechPayloads.UsesNativeTracking(launch) || CeleTechPayloads.UsesNativeContacts(type))
            return true;
        if (launch?.GetMethodBody() == null)
            return false;
        var body = PatchProcessor.GetOriginalInstructions(launch);
        if (body.Count(op => op.opcode == OpCodes.Call && op.Calls(original)) != 1)
            return false;
        return IsNativeOverlayLaunch(launch, original, body) ||
            body.All(op => op.Calls(original) || op.IsLdarg() || op.LoadsConstant(0) ||
                op.opcode == OpCodes.Nop || op.opcode == OpCodes.Ret ||
                op.opcode == OpCodes.Stfld && op.operand is System.Reflection.FieldInfo field &&
                field.DeclaringType == launch.DeclaringType);
    }

    private static bool IsNativeOverlayLaunch(MethodInfo launch, MethodInfo native, List<CodeInstruction> body)
    {
        var overlay = AccessTools.DeclaredMethod(typeof(MoteMaker), nameof(MoteMaker.MakeInteractionOverlay),
            new[] { typeof(ThingDef), typeof(TargetInfo), typeof(TargetInfo), typeof(Vector3), typeof(Vector3) });
        int call = body.FindIndex(op => op.Calls(native));
        if (call < 0 || !body.Take(call).All(op => op.IsLdarg() || op.opcode == OpCodes.Nop))
            return false;
        var tail = body.Skip(call + 1).ToArray();
        return tail.Count(op => op.Calls(overlay)) == 1 &&
            tail.All(op => op.opcode != OpCodes.Stfld && op.opcode != OpCodes.Ldflda ||
                op.operand is System.Reflection.FieldInfo field && field.DeclaringType == launch.DeclaringType &&
                typeof(Mote).IsAssignableFrom(field.FieldType)) &&
            tail.All(op => op.operand is not MethodInfo method ||
                method == overlay || method.DeclaringType == typeof(Vector3) ||
                method.DeclaringType == typeof(Vector3Utility) || method.DeclaringType == typeof(IntVec3Utility) || method.DeclaringType == typeof(IntVec3) ||
                method.DeclaringType == typeof(TargetInfo) || method == AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Position)) ||
                method == AccessTools.PropertyGetter(typeof(BuildableDef), nameof(BuildableDef.Altitude)) ||
                method.DeclaringType == launch.DeclaringType && method.IsSpecialName &&
                method.ReturnType == typeof(float) && method.GetParameters().Length == 0);
    }
    private static void InstallTrajectorySamples()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projectile-trail-samples");
        var origin = AccessTools.Field(typeof(Projectile), "origin");
        var destination = AccessTools.Field(typeof(Projectile), "destination");
        foreach (var type in GenTypes.AllSubclasses(typeof(Projectile)))
        {
            MethodInfo sample = null;
            try
            {
                var drawAt = AccessTools.DeclaredMethod(type, "DrawAt", new[] { typeof(Vector3), typeof(bool) });
                if (drawAt != null)
                {
                    foreach (var called in PatchProcessor.GetOriginalInstructions(drawAt).Select(op => op.operand).OfType<MethodInfo>().Distinct())
                    {
                        if (called.DeclaringType != type || called.IsStatic || called.ReturnType != typeof(Vector3) ||
                            called.GetParameters() is not [{ ParameterType: var input }] || input != typeof(float))
                            continue;
                        if (ReadsLinearTrajectory(PatchProcessor.GetOriginalInstructions(called), origin, destination))
                            harmony.Patch(called, prefix: Hook(nameof(SampleDrawTrajectory)));
                    }
                }
                sample = AccessTools.DeclaredMethod(type, "GetCurrentPosition", new[] { typeof(float) });
                if (sample?.ReturnType == typeof(Vector3) && !sample.IsStatic &&
                    Harmony.GetPatchInfo(sample)?.Owners.Contains(harmony.Id) != true &&
                    ReadsLinearTrajectory(PatchProcessor.GetOriginalInstructions(sample), origin, destination))
                    harmony.Patch(sample, prefix: Hook(nameof(SampleTrajectory)));
            }
            catch (Exception error)
            {
                IntegrationStatus.NoteFailure("Projectile flight", sample?.ToString() ?? type.FullName, error);
            }
        }
    }

    private static bool ReadsLinearTrajectory(List<CodeInstruction> body, FieldInfo origin, FieldInfo destination) =>
        body.Any(op => op.LoadsField(origin)) && body.Any(op => op.LoadsField(destination)) &&
        body.All(op => op.operand is not MethodInfo call || call.DeclaringType == typeof(Vector3));

    private static bool SampleTrajectory(Projectile __instance, float __0, ref Vector3 __result)
    {
        if (!TryFlight(__instance, out var route) || route.NativeSteering)
            return true;
        __result = route.Position(route.Total * Mathf.Clamp01(__0));
        return false;
    }

    internal static bool SampleDrawTrajectory(Projectile __instance, float __0, ref Vector3 __result)
    {
        if (!TryFlight(__instance, out var route) || route.NativeSteering)
            return true;
        float sampled = route.Total * Mathf.Clamp01(__0);
        float current = route.Progress(Remaining(__instance));
        float receiving = route.Inbound + route.Vertical;
        if (current >= receiving && sampled < receiving)
            sampled = receiving;
        else if (current < receiving && current >= route.Inbound && sampled < route.Inbound)
            sampled = route.Inbound;
        __result = route.Position(sampled);
        return false;
    }

    private static void UseFlightClock(Projectile __instance, ref float __result)
    {
        if (FlightTicks(__instance) is int ticks)
            __result = ticks;
    }

    private static bool IsFront(Projectile shot) => BandProjectileFront.Front?.IsInstanceOfType(shot) == true;

    private static bool KeepNativeRelay(Thing proj) => proj != submitting;

    private static void EndLaunch(Projectile __instance, LaunchState __state)
    {
        submitting = __state.Previous;
        launching = __state.PreviousLaunch;
        if (__state.Cancelled && __instance.Spawned)
            __instance.Destroy();
    }

    private static void AfterLaunch(Projectile __instance, LaunchState __state, bool __runOriginal)
    {
        if (!__runOriginal || __instance.Destroyed)
            return;
        if (!__state.Plan.valid)
        {
            if (TryFlight(__instance, out var old) && ReferenceEquals(old, __state.PriorRoute))
                flights.Remove(__instance);
            return;
        }
        var bands = ABBands.CompOf(__instance.Map ?? __instance.Launcher?.Map);
        if (bands == null)
            return;
        var plan = __state.Plan;
        var exit = bands.Translate(plan.opening, plan.targetBand);
        // Keep the native scattered destination. A scatter across a gutter is unsafe.
        if (bands.BandOf(Destination(__instance).ToIntVec3()) != plan.targetBand ||
            bands.InGutter(Destination(__instance).ToIntVec3()))
            Destination(__instance) = __instance.usedTarget.Cell.ToVector3Shifted();

        Origin(__instance) = __state.Start;
        var entrance = bands.Translate(plan.opening, plan.rootBand);
        var route = Create(__instance, entrance, exit, bands);
        bool instant = RoutedAttachedMotes.UsesInstantBeam(__instance);
        route.Ticks = instant ? 1 :
            Math.Max(1, Mathf.CeilToInt(route.Total / __instance.def.projectile.SpeedTilesPerTick));
        Remaining(__instance) = Lifetime(__instance) = route.Ticks;
        flights.Remove(__instance);
        flights.Add(__instance, route);
        launches++;
        if (instant)
            CompleteInstantRoute(__instance);
        else
            BandDraw.Observe(__instance);
    }

    private static Route Create(Projectile shot, IntVec3 entrance, IntVec3 exit, ABBandMap bands, Vector3 offset = default)
    {
        var start = Origin(shot);
        var end = Destination(shot);
        start.y = end.y = shot.def.Altitude;
        var entryPoint = entrance.ToVector3Shifted() + offset;
        entryPoint.y = start.y;
        var exitPoint = exit.ToVector3Shifted() + offset;
        exitPoint.y = end.y;
        var route = new Route
        {
            Start = start, Entrance = entryPoint, Exit = exitPoint, End = end,
            SourceBand = bands.BandOf(entrance), TargetBand = bands.BandOf(exit), Slot = bands.Slot,
            Inbound = (entryPoint - start).MagnitudeHorizontal()
        };
        route.Vertical = Math.Abs(route.TargetBand - route.SourceBand) * FloorTravel;
        route.Total = route.Inbound + route.Vertical + (end - exitPoint).MagnitudeHorizontal();
        return route;
    }

    private static bool TryFlight(Projectile shot, out Route route) => flights.TryGetValue(shot, out route);
    internal static bool TryInheritShaft(Projectile parent, IntVec3 from, IntVec3 target, ABBandMap bands,
        out ABShotSolution plan)
    {
        plan = default;
        if (!TryFlight(parent, out var route) || bands.BandOf(target) != route.TargetBand ||
            !from.InBounds(parent.Map) || !target.InBounds(parent.Map) || bands.InGutter(from) || bands.InGutter(target))
            return false;
        plan = new ABShotSolution
        {
            valid = true, opening = route.Exit.ToIntVec3(),
            rootBand = bands.BandOf(from), targetBand = route.TargetBand
        };
        return true;
    }

    internal static bool CompleteInstantRoute(Projectile shot)
    {
        if (!TryFlight(shot, out var route))
            return true;
        var map = shot.Map;
        var bands = ABBands.CompOf(map);
        int upper = Math.Max(route.SourceBand, route.TargetBand);
        if (bands?.Banded != true || !BandDraw.ColumnOpen(map, bands,
            route.Entrance.ToIntVec3(), upper, Math.Min(route.SourceBand, route.TargetBand)))
        {
            shot.Destroy();
            return false;
        }
        route.Finished = route.End;
        shot.Position = route.End.ToIntVec3();
        return true;
    }

    internal static bool Carries(Projectile shot) => TryFlight(shot, out _);

    internal static int VisibleFlightDelay(int nativeDelay, Projectile shot) =>
        TryFlight(shot, out var route) ? Math.Min(nativeDelay, Math.Max(-1, route.Ticks - 3)) : nativeDelay;
    internal static Vector3 ReceivingOrigin(Projectile shot) => TryFlight(shot, out var route) ? route.Exit : Origin(shot);

    internal static bool TryAttachedRoute(Projectile shot, out Vector3 start, out Vector3 entrance, out Vector3 exit)
    {
        if (TryFlight(shot, out var route) && route.SourceBand != route.TargetBand)
        {
            (start, entrance, exit) = (route.Start, route.Entrance, route.Exit);
            return true;
        }
        return TryEffectSegments(shot, out start, out entrance, out exit);
    }

    internal static Vector3 AttachedDestination(Projectile shot) => Destination(shot);

    internal static Vector3 AttachedTip(Projectile shot) =>
        TryFlight(shot, out var route) && !route.NativeSteering ? RoutePosition(shot, route) : shot.ExactPosition;
    internal static bool TryEffectSegments(Projectile shot, out Vector3 start, out Vector3 entrance, out Vector3 exit,
        bool knownRelay = false)
    {
        start = entrance = exit = default;
        if (TryFlight(shot, out var route))
        {
            if (route.TargetBand == route.SourceBand || ABBands.CompOf(shot.Map) is not { } physical ||
                physical.BandOf(shot.Position) != route.TargetBand)
                return false;
            (start, entrance, exit) = (route.Start, route.Entrance, route.Exit);
            return true;
        }
        if ((!knownRelay && !ABCombatRelay.Handles(shot)) || shot.Launcher is not { } launcher ||
            ABBands.CompOf(shot.Map) is not { Banded: true } bands)
            return false;
        exit = Origin(shot);
        start = launcher.DrawPos;
        int source = bands.BandOf(start.ToIntVec3());
        if (source == bands.BandOf(exit.ToIntVec3()) || bands.InGutter(exit.ToIntVec3()))
            return false;
        entrance = bands.Translate(exit.ToIntVec3(), source).ToVector3Shifted();
        return true;
    }

    private static Vector3 RoutePosition(Projectile shot, Route route) =>
        route.Checking ?? route.Finished ?? route.Position(route.Progress(Remaining(shot)));

    internal static IntVec3 PhysicalCell(Projectile shot, IntVec3 native) =>
        TryFlight(shot, out var route) && !route.NativeSteering ? RoutePosition(shot, route).ToIntVec3() : native;

    internal static int? ReceivingBand(Projectile shot) => TryFlight(shot, out var route) ? route.TargetBand : null;

    internal static bool IsReceivingCell(Projectile shot, IntVec3 cell) =>
        ReceivingBand(shot) is int floor && ABBands.CompOf(shot.Map) is { } bands &&
        cell.InBounds(shot.Map) && !bands.InGutter(cell) && bands.BandOf(cell) == floor;

    internal static bool UpdateTrackingDestination(Projectile shot, Vector3 value)
    {
        if (!TryFlight(shot, out var route))
            return false;
        if (!IsReceivingCell(shot, value.ToIntVec3()))
            return true;
        if (!CeleTechPayloads.UsesNativeContacts(shot.GetType()) && CanSteer(shot, value.ToIntVec3(), out _))
            HandOffSteering(shot);
        if (!route.NativeSteering)
            route.End = value;
        Destination(shot) = value;
        return true;
    }

    internal static bool CanSteer(Projectile shot, IntVec3 destination, out Vector3 origin)
    {
        origin = default;
        var map = shot.Map;
        if (!TryFlight(shot, out var route) || route.Finished.HasValue || destination.IsValid == false ||
            ABBands.CompOf(map) is not { } bands || !destination.InBounds(map) || bands.InGutter(destination) ||
            bands.BandOf(shot.Position) != route.TargetBand || bands.BandOf(destination) != route.TargetBand)
            return false;
        origin = route.Exit;
        return true;
    }

    internal static bool HandOffSteering(Projectile shot)
    {
        if (!TryFlight(shot, out var route) || route.NativeSteering)
            return false;
        var current = RoutePosition(shot, route);
        // If a correction is immaterial, the native method leaves the timer unchanged.
        Destination(shot) = route.End;
        var speed = shot.def.projectile.SpeedTilesPerTick;
        Remaining(shot) = Math.Max(1, Mathf.CeilToInt((route.End - current).MagnitudeHorizontal() / speed));
        Origin(shot) = current;
        route.NativeSteering = true;
        return true;
    }

    internal static bool InFlight(Projectile shot) =>
        TryFlight(shot, out var route) && route.Finished == null && Remaining(shot) > 0;

    internal static bool HasRangeHeading(Projectile shot) => !TryFlight(shot, out var route) ||
        route.Start.ToIntVec3() != route.Entrance.ToIntVec3() || route.End.ToIntVec3() != route.Exit.ToIntVec3();

    internal static Vector3? BeginRangeExtension(Projectile shot)
    {
        if (!TryFlight(shot, out var route))
            return null;
        var direction = (route.End - route.Exit).Yto0();
        if (direction.MagnitudeHorizontalSquared() < 0.0001f)
        {
            direction = (route.Entrance - route.Start).Yto0();
            if (direction.MagnitudeHorizontalSquared() < 0.0001f)
                return null;
        }
        var source = Origin(shot);
        Origin(shot) = route.End - direction.normalized * route.Total;
        return source;
    }

    internal static Vector3? BeginLocalRangeExtension(Projectile shot, ref float range)
    {
        if (!TryFlight(shot, out var route))
            return null;
        var source = Origin(shot);
        Origin(shot) = route.Exit;
        range = Math.Max(0f, range - route.Inbound - route.Vertical);
        return source;
    }

    internal static void SetNativeContactPosition(Projectile shot, IntVec3 cell)
    {
        if (TryFlight(shot, out var route) && route.Checking.HasValue)
        {
            if (shot.Position != cell)
                shot.Position = cell;
            route.Checking = AtFlightAltitude(shot, cell);
        }
    }

    internal static float NativeContactDistance(Projectile shot, IntVec3 cell, IntVec3 initial)
    {
        if (TryFlight(shot, out var route) && ABBands.CompOf(shot.Map) is { } bands &&
            bands.BandOf(cell) == route.TargetBand)
            return route.Inbound + route.Vertical + route.Exit.ToIntVec3().DistanceTo(cell);
        return initial.DistanceTo(cell);
    }

    internal static void EndRangeExtension(Projectile shot, Vector3? source, bool completed)
    {
        if (source is not Vector3 original || !TryFlight(shot, out var route))
            return;
        Origin(shot) = original;
        if (completed && ABBands.CompOf(shot.Map) is { } bands)
        {
            var end = Destination(shot);
            var rect = bands.RectOfBand(route.TargetBand);
            var delta = end - route.Exit;
            float Limit(float start, float shift, int min, int max) => shift == 0f ? 1f :
                ((shift > 0f ? max + 0.999f : min + 0.001f) - start) / shift;
            float portion = Mathf.Clamp01(Mathf.Min(Limit(route.Exit.x, delta.x, rect.minX, rect.maxX),
                Limit(route.Exit.z, delta.z, rect.minZ, rect.maxZ)));
            route.End = route.Exit + delta * portion;
            route.End.y = route.Exit.y;
            route.Total = route.Inbound + route.Vertical + (route.End - route.Exit).MagnitudeHorizontal();
            route.Ticks = Math.Max(1, Mathf.CeilToInt(route.Total / shot.def.projectile.SpeedTilesPerTick));
        }
        Destination(shot) = route.End;
        Remaining(shot) = Lifetime(shot) = route.Ticks;
    }

    internal static float FrontDistance(IntVec3 cell, IntVec3 original, Projectile shot)
    {
        if (TryFlight(shot, out var route) && TryFrontSegment(shot, out var start, out _) &&
            start.ToIntVec3() != route.Start.ToIntVec3())
            return route.Inbound + route.Vertical + start.ToIntVec3().DistanceTo(cell);
        return cell.DistanceTo(original);
    }

    internal static int? FlightTicks(Projectile shot) => TryFlight(shot, out var route) && !route.NativeSteering ? route.Ticks : null;

    internal static bool TryReceivingFrontExtent(Projectile shot, out float traveled, out float total)
    {
        traveled = total = 0f;
        if (!TryFlight(shot, out var route) || route.NativeSteering ||
            ABBands.CompOf(shot.Map) is not { } bands || bands.BandOf(shot.Position) != route.TargetBand)
            return false;
        float receiving = (RoutePosition(shot, route) - route.Exit).MagnitudeHorizontal();
        traveled = route.Inbound + receiving;
        total = route.Total - route.Vertical;
        return traveled > 0.001f && total > 0.001f;
    }
    internal static bool TryFrontSegment(Projectile shot, out Vector3 start, out Vector3 tip) =>
        TrySegment(shot, out start, out _, out tip);

    internal static bool TrySegment(Projectile shot, out Vector3 start, out Vector3 ahead, out Vector3 tip)
    {
        start = ahead = tip = default;
        if (!TryFlight(shot, out var route) || route.NativeSteering || ABBands.CompOf(shot.Map) is not { } bands)
            return false;
        tip = RoutePosition(shot, route);
        int floor = bands.BandOf(tip.ToIntVec3());
        start = floor == route.SourceBand ? route.Start : floor == route.TargetBand ? route.Exit : tip;
        ahead = floor == route.SourceBand ? route.Entrance : floor == route.TargetBand ? route.End : tip;
        return true;
    }

    internal static float FrontInboundDistance(Projectile shot) =>
        TryFlight(shot, out var route) && ABBands.CompOf(shot.Map)?.BandOf(shot.Position) == route.TargetBand
            ? route.Inbound
            : 0f;

    internal static void StopFront(Projectile shot)
    {
        if (TryFlight(shot, out var route) && route.Finished == null)
        {
            route.Finished = RoutePosition(shot, route);
            shot.Position = route.Finished.Value.ToIntVec3();
            ended++;
        }
    }

    private static void PhysicalPosition(Projectile __instance, ref Vector3 __result)
    {
        if (TryFlight(__instance, out var route) && !route.NativeSteering)
            __result = RoutePosition(__instance, route);
    }

    private static void PhysicalArcHeight(Projectile __instance, ref float __result)
    {
        if (TryFlight(__instance, out var route) && !route.NativeSteering)
            __result = Mathf.Min(__instance.def.projectile.arcHeightFactor, (route.Total - route.Vertical) * 0.2f);
    }

    private static void FinishedArc(Projectile __instance, ref float __result)
    {
        if (TryFlight(__instance, out var route) && route.Finished.HasValue)
            __result = 1f;
    }

    internal static Projectile TerminalProjectile(TargetInfo contact) =>
        impacting.Shot is { } shot && impacting.Map == contact.Map && impacting.Cell == contact.Cell ? shot : null;

    internal static Vector3 ImpactDrawPosition(Projectile shot)
    {
        var draw = shot.DrawPos;
        if (impacting.Shot != shot || draw.ToIntVec3() == impacting.Cell)
            return draw;
        var point = impacting.Cell.ToVector3Shifted();
        point.y = draw.y;
        return point;
    }

    internal static bool TryClipImpactTrail(Map map, Vector3 impact, ref Vector3 previous)
    {
        if (impacting.Shot is not { } shot || impacting.Map != map || !TryFlight(shot, out var route) ||
            !TrySegment(shot, out var entry, out _, out var tip) ||
            (impact - tip).MagnitudeHorizontalSquared() > 0.0001f ||
            (entry - tip).MagnitudeHorizontalSquared() < 0.0001f)
            return false;
        entry.y = previous.y;
        previous = entry;
        return true;
    }

    private static void PhysicalRotation(Projectile __instance, ref Quaternion __result)
    {
        if (TryFlight(__instance, out var route) && !route.NativeSteering)
        {
            bool source = route.Checking is Vector3 contact && ABBands.CompOf(__instance.Map) is { } bands
                ? bands.BandOf(contact.ToIntVec3()) == route.SourceBand
                : route.Progress(Remaining(__instance)) < route.Inbound;
            var line = source ? route.Entrance - route.Start : route.End - route.Exit;
            if (line.MagnitudeHorizontalSquared() > 0.0001f)
                __result = Quaternion.LookRotation(line.Yto0());
        }
    }

    private static void KeepHitOnFloor(Projectile __instance, Thing thing, ref bool __result)
    {
        if (__result && TryFlight(__instance, out var route) &&
            !BandCompatibility.SameFloor(__instance.Map, route.Checking?.ToIntVec3() ?? __instance.Position, thing.Position))
            __result = false;
    }

    private static void PrepareTerminalImpact(Projectile __instance, out TerminalImpact __state)
    {
        __state = new TerminalImpact(impacting, null, default, default);
        if (TryFlight(__instance, out var route) && !route.NativeSteering && route.Checking == null &&
            (!route.Finished.HasValue && Remaining(__instance) <= 0 || RoutedAttachedMotes.UsesInstantBeam(__instance)))
        {
            __instance.Position = route.End.ToIntVec3();
            __state = new TerminalImpact(impacting, route, Origin(__instance), route.Exit);
            Origin(__instance) = route.Exit;
        }
        impacting = Carries(__instance) ? new(__instance, __instance.Map, __instance.Position) : default;
    }

    private static void EndImpact(Projectile __instance, TerminalImpact __state)
    {
        impacting = __state.Previous;
        if (__state.Route != null && TryFlight(__instance, out var current) &&
            ReferenceEquals(current, __state.Route) && Origin(__instance) == __state.Local)
            Origin(__instance) = __state.Origin;
    }

    private static void FinishAtTarget(Projectile __instance)
    {
        if (TryFlight(__instance, out var route) && !route.Finished.HasValue)
        {
            route.Finished = route.End.ToIntVec3() == __instance.Position ? route.End :
                AtFlightAltitude(__instance, __instance.Position);
            ended++;
        }
    }

    private static void CheckCell(Projectile __instance, IntVec3 c)
    {
        if (TryFlight(__instance, out var route) && route.Checking.HasValue)
            route.Checking = AtFlightAltitude(__instance, c);
    }

    private static Vector3 AtFlightAltitude(Projectile shot, IntVec3 cell)
    {
        var point = cell.ToVector3Shifted();
        point.y = shot.def.Altitude;
        return point;
    }

    private static IEnumerable<CodeInstruction> ImpactOnRoute(IEnumerable<CodeInstruction> instructions,
        System.Reflection.MethodBase original)
    {
        var body = instructions.ToList();
        var impacts = body.Where(call => call.Calls(ImpactMethod)).ToArray();
        int expected = original == Step ? 1 : 2;
        if (original == Step && HasShieldImpact(body))
            expected++;
        NativePatchContract.Require(original, impacts.Length == expected && impacts.All(call => call.opcode == OpCodes.Callvirt),
            "Native intercept impact");
        var replacement = AccessTools.DeclaredMethod(typeof(BandProjectileFlight), nameof(ImpactAtCheck));
        foreach (var call in impacts)
            NativePatchContract.Replace(body, call, replacement);
        return body;
    }

    private static bool HasShieldImpact(List<CodeInstruction> body)
    {
        // Match the added shield impact as well as the vanilla one. Retain the
        // foreign shield decision and its return path.
        int index = body.FindIndex(op => op.operand is System.Reflection.MethodInfo method &&
            method.DeclaringType?.FullName == "EccentricProjectiles.HarmonyPatches" && method.Name == "CheckIntercept");
        return index >= 0 && index + 7 < body.Count &&
            (body[index + 1].opcode == OpCodes.Brfalse || body[index + 1].opcode == OpCodes.Brfalse_S) &&
            body[index + 2].opcode == OpCodes.Ldarg_0 && body[index + 3].opcode == OpCodes.Ldnull &&
            body[index + 4].LoadsConstant(1) && body[index + 5].Calls(ImpactMethod) &&
            body[index + 6].LoadsConstant(1) && body[index + 7].opcode == OpCodes.Ret;
    }

    private static void ImpactAtCheck(Projectile shot, Thing hit, bool blockedByShield)
    {
        if (TryFlight(shot, out var route) && route.Checking is Vector3 point)
            shot.Position = point.ToIntVec3();
        RoutedImpact(shot, hit, blockedByShield);
        if (blockedByShield && IsFront(shot) && !shot.Destroyed)
            StopFront(shot);
    }

    private static void RoutedImpact(Projectile shot, Thing hit, bool shielded)
    {
        var prior = impacting;
        impacting = Carries(shot) ? new(shot, shot.Map, shot.Position) : default;
        try { Impact(shot, hit, shielded); }
        finally { impacting = prior; }
    }

    private static void PrepareStep(Projectile __instance)
    {
        if (TryFlight(__instance, out var route))
            route.PreviousTicks = Remaining(__instance);
    }

    private static IEnumerable<CodeInstruction> SplitCollisionStep(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, typeof(BandProjectileFlight), Step, nameof(Advance));

    private static bool Advance(Projectile shot, Vector3 oldPosition, Vector3 newPosition)
    {
        if (!TryFlight(shot, out var route))
            return Intercepts(shot, oldPosition, newPosition);

        if (route.Finished.HasValue)
            return true;
        var map = shot.Map;
        var bands = ABBands.CompOf(map);
        if (bands?.Banded != true)
        {
            route.Finished = AtFlightAltitude(shot, shot.Position);
            shot.Destroy();
            return true;
        }

        if (route.NativeSteering)
            return Test(shot, route, bands, oldPosition, newPosition, Origin(shot));

        float before = route.Progress(route.PreviousTicks);
        float after = route.Progress(Remaining(shot));
        try
        {
            if (before < route.Inbound && Test(shot, route, bands, oldPosition, route.Position(Math.Min(after, route.Inbound)), route.Start))
                return true;

            int direction = Math.Sign(route.TargetBand - route.SourceBand);
            int steps = Math.Abs(route.TargetBand - route.SourceBand);
            for (int step = 1; step <= steps; step++)
            {
                float crossing = route.Inbound + step * FloorTravel;
                if (before >= crossing || after < crossing)
                    continue;
                int priorBand = route.SourceBand + (step - 1) * direction;
                int nextBand = priorBand + direction;
                int upper = Math.Max(priorBand, nextBand);
                if (BandDraw.ColumnOpen(map, bands, route.Entrance.ToIntVec3(), upper, Math.Min(priorBand, nextBand)))
                {
                    crosses++;
                    continue;
                }

                var stopped = bands.Translate(route.Entrance.ToIntVec3(), priorBand);
                shot.Position = stopped;
                route.Checking = AtFlightAltitude(shot, stopped);
                route.Finished = route.Checking;
                closed++;
                ended++;
                RoutedImpact(shot, null, false);
                if (!shot.Destroyed && CeleTechPayloads.UsesNativeContacts(shot.GetType()))
                    shot.Destroy();
                return true;
            }

            return after > route.Inbound + route.Vertical &&
                Test(shot, route, bands, before <= route.Inbound + route.Vertical ? route.Exit : oldPosition, newPosition, route.Exit);
        }
        finally
        {
            route.Checking = null;
        }
    }

    private static bool Test(Projectile shot, Route route, ABBandMap bands, Vector3 from, Vector3 to, Vector3 localOrigin)
    {
        if (from == to)
            return false;
        var origin = Origin(shot);
        var position = from.ToIntVec3();
        if (bands.BandOf(shot.Position) != bands.BandOf(position))
            shot.Position = position;
        Origin(shot) = localOrigin;
        route.Checking = to;
        try
        {
            bool intercepted = Intercepts(shot, from, to);
            if (!shot.Destroyed && CeleTechPayloads.UsesNativeContacts(shot.GetType()))
            {
                CeleTechPayloads.CheckNativeContacts(shot, from, to);
                intercepted = shot.Destroyed;
            }
            if (!intercepted)
                return false;
            if (IsFront(shot) && !shot.Destroyed)
                return true;
            route.Finished = route.Checking;
            ended++;
            return true;
        }
        finally
        {
            // An Impact hook can launch this same instance again with a new origin.
            if (TryFlight(shot, out var active) && ReferenceEquals(route, active) && Origin(shot) == localOrigin)
                Origin(shot) = origin;
        }
    }

    private static void ExposeFlight(Projectile __instance)
    {
        if (Scribe.mode is not (LoadSaveMode.Saving or LoadSaveMode.LoadingVars))
            return;
        CeleTechPayloads.Expose(__instance);
        bool saved = TryFlight(__instance, out var route);
        var entrance = saved ? route.Entrance.ToIntVec3() : IntVec3.Invalid;
        var exit = saved ? route.Exit.ToIntVec3() : IntVec3.Invalid;
        var offset = saved ? (route.Entrance - entrance.ToVector3Shifted()).Yto0() : Vector3.zero;
        int ticks = saved ? route.Ticks : 0;
        var stopped = route?.Finished?.ToIntVec3() ?? IntVec3.Invalid;
        bool nativeSteering = route?.NativeSteering == true;
        Scribe_Values.Look(ref nativeSteering, "aasbext_flightNativeSteering", false);
        Scribe_Values.Look(ref stopped, "aasbext_flightStopped", IntVec3.Invalid);
        Scribe_Values.Look(ref entrance, "aasbext_flightEntrance", IntVec3.Invalid);
        Scribe_Values.Look(ref exit, "aasbext_flightExit", IntVec3.Invalid);
        Scribe_Values.Look(ref offset, "aasbext_flightApertureOffset", Vector3.zero);
        Scribe_Values.Look(ref ticks, "aasbext_flightTicks", 0);
        if (Scribe.mode == LoadSaveMode.LoadingVars && ticks > 0)
            LongEventHandler.ExecuteWhenFinished(() =>
            {
                if (__instance is { Spawned: true } && ABBands.CompOf(__instance.Map) is { Banded: true } bands &&
                    entrance.InBounds(__instance.Map) && exit.InBounds(__instance.Map) &&
                    !bands.InGutter(entrance) && !bands.InGutter(exit) &&
                    bands.BandOf(entrance) != bands.BandOf(exit) && Ready)
                {
                    if (!(Mathf.Abs(offset.x) <= 0.4995f && Mathf.Abs(offset.z) <= 0.4995f))
                        offset = Vector3.zero;
                    var restored = Create(__instance, entrance, exit, bands, offset.Yto0());
                    restored.Ticks = ticks;
                    restored.NativeSteering = nativeSteering;
                    restored.Finished = stopped.IsValid ? AtFlightAltitude(__instance, stopped) : null;
                    flights.GetValue(__instance, _ => restored);
                    BandProjectileEffects.RestoreClock(__instance, ticks);
                    BandDraw.Observe(__instance);
                }
                else if (__instance.Spawned && !__instance.Destroyed)
                    __instance.Destroy();
            });
    }
}
