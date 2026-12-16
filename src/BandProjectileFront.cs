using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using AsAboveSoBelow;
using HarmonyLib;
using UnityEngine;
using VEF.Weapons;
using Verse;

namespace AASB2ExtendedCompatibility;

// Keep the native front's damage, animation and hit history. Only its local segment
// changes at the aperture. The packed gap between floors is never a damage line.
internal static class BandProjectileFront
{
    internal static readonly Type Front = AccessTools.TypeByName("VEF.Weapons.ExpandableProjectile");
    private static readonly ConditionalWeakTable<Type, Contract> contracts = new();
    private sealed record Contract(bool Valid);
    private static readonly MethodInfo Draw = AccessTools.DeclaredMethod(typeof(Graphics), nameof(Graphics.DrawMesh),
        new[] { typeof(Mesh), typeof(Matrix4x4), typeof(Material), typeof(int) });
    private static Action<Mesh, Matrix4x4, Material, int> drawNative;
    // RimWorld inspects static field types in Dev Mode before initializing float menus.
    private static AccessTools.FieldRef<object, bool> stopped;
    [ThreadStatic] private static float footprintInbound;
    [ThreadStatic] private static Projectile terminalFront;
    [ThreadStatic] private static Vector3 terminalStart;
    internal static bool Ready { get; private set; }

    internal static void Install()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projectile-front");
        try
        {
            drawNative = Draw.CreateDelegate<Action<Mesh, Matrix4x4, Material, int>>();
            stopped = AccessTools.FieldRefAccess<bool>(Front, "stopped");
            void Bind(string name, string hook, bool before = false, bool rewrite = false)
            {
                var method = AccessTools.DeclaredMethod(Front, name);
                var patch = new HarmonyMethod(typeof(BandProjectileFront), hook);
                harmony.Patch(method, prefix: before ? patch : null,
                    postfix: !before && !rewrite ? patch : null, transpiler: rewrite ? patch : null);
            }

            Bind("get_StartingPosition", nameof(UseSegmentStart));
            Bind("get_IsMoving", nameof(KeepMoving));
            Bind("get_UpdateRateTicks", nameof(KeepMovingCadence));
            Bind("get_CurPosition", nameof(UseSegmentTip), before: true);
            Bind(nameof(ExpandableProjectile.MakeProjectileLine), nameof(RestrictFootprint));
            Bind(nameof(ExpandableProjectile.MakeProjectileLine), nameof(KeepConeWidth), rewrite: true);
            harmony.Patch(AccessTools.DeclaredMethod(Front, nameof(ExpandableProjectile.MakeProjectileLine)),
                prefix: new HarmonyMethod(typeof(BandProjectileFront), nameof(BeginFootprint)),
                finalizer: new HarmonyMethod(typeof(BandProjectileFront), nameof(EndFootprint)));
            Bind("StopMotion", nameof(StopAtFront));
            Bind("GetCellsToDamage", nameof(KeepMinimumTravel), rewrite: true);
            Bind(nameof(ExpandableProjectile.DrawProjectile), nameof(SkipEmptyDraw), before: true);
            Bind(nameof(ExpandableProjectile.DrawProjectile), nameof(ProjectMesh), rewrite: true);
            var extend = AccessTools.DeclaredMethod(Front, nameof(ExpandableProjectile.SetDestinationToMax));
            harmony.Patch(extend, prefix: new HarmonyMethod(typeof(BandProjectileFront), nameof(BeginRange)),
                finalizer: new HarmonyMethod(typeof(BandProjectileFront), nameof(EndRange)));
            Ready = true;
            InstallDistanceConsumers();
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Projectile flight", "growing front", error);
        }
    }

    internal static bool Supports(ThingDef def) => Ready &&
        def is ExpandableProjectileDef &&
        def.thingClass is Type type && Front.IsAssignableFrom(type) && contracts.GetValue(type, CheckContract).Valid;

    private static Contract CheckContract(Type type)
    {
        bool Preserves(string method, Type[] parameters)
        {
            for (var current = type; current != Front; current = current.BaseType)
            {
                if (AccessTools.DeclaredMethod(current, method, parameters) is not { } body)
                    continue;
                var parent = AccessTools.Method(current.BaseType, method, parameters);
                if (PatchProcessor.GetOriginalInstructions(body).Count(op => op.Calls(parent)) != 1)
                    return false;
            }
            return true;
        }
        return new(AccessTools.PropertyGetter(type, "ExactPosition")?.DeclaringType == Front &&
            AccessTools.Method(type, "ImpactSomething")?.DeclaringType == typeof(Projectile) &&
            Preserves("TickInterval", new[] { typeof(int) }) &&
            Preserves(nameof(Projectile.Launch), BandProjectileFlight.LaunchArguments));
    }

    private static bool BeginRange(ExpandableProjectile __instance, out Vector3? __state)
    {
        bool heading = BandProjectileFlight.HasRangeHeading(__instance);
        __state = heading ? BandProjectileFlight.BeginRangeExtension(__instance) : null;
        return heading;
    }

    private static void EndRange(ExpandableProjectile __instance, Vector3? __state, Exception __exception) =>
        BandProjectileFlight.EndRangeExtension(__instance, __state, __exception == null);

    private static readonly MethodInfo Distance = AccessTools.DeclaredMethod(typeof(IntVec3Utility), nameof(IntVec3Utility.DistanceTo),
        new[] { typeof(IntVec3), typeof(IntVec3) });

    private static void InstallDistanceConsumers()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projectile-front-distance");
        foreach (var type in GenTypes.AllSubclasses(Front))
        {
            var body = AccessTools.DeclaredMethod(type, nameof(ExpandableProjectile.DoDamage), new[] { typeof(IntVec3) });
            if (body?.GetMethodBody() == null)
                continue;
            try
            {
                var code = PatchProcessor.GetOriginalInstructions(body);
                if (code.Count(op => op.Calls(Distance)) == 1 && code.Any(op => op.Calls(AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Position)))))
                    harmony.Patch(body, transpiler: new HarmonyMethod(typeof(BandProjectileFront), nameof(UseLocalDistance)));
            }
            catch (Exception error)
            {
                IntegrationStatus.NoteFailure("Projectile flight", body.ToString(), error);
            }
        }
    }

    private static IEnumerable<CodeInstruction> UseLocalDistance(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, typeof(BandProjectileFlight), Distance,
            nameof(BandProjectileFlight.FrontDistance), new CodeInstruction(OpCodes.Ldarg_0));

    private static bool TryLocalFront(ExpandableProjectile shot, out Vector3 start, out Vector3 tip)
    {
        if (BandProjectileFlight.TrySegment(shot, out start, out var end, out tip))
        {
            // The native width divides by the segment length. A downward route may
            // terminate at its exit, so retain the incoming heading on that floor.
            if (end.ToIntVec3() == start.ToIntVec3() &&
                BandProjectileFlight.TryEffectSegments(shot, out var source, out var entrance, out var exit) &&
                start.ToIntVec3() == exit.ToIntVec3() && ABBands.CompOf(shot.Map) is { } bands)
            {
                var incoming = (entrance - source).Yto0();
                var projected = start - incoming.normalized;
                if (incoming.MagnitudeHorizontalSquared() > 0.0001f &&
                    bands.RectOfBand(bands.BandOf(start.ToIntVec3())).Contains(projected.ToIntVec3()))
                    start = projected;
            }
            return true;
        }
        if (!ABCombatRelay.Handles(shot))
            return false;
        start = BandProjectileFlight.ReceivingOrigin(shot);
        tip = shot.ExactPosition;
        return true;
    }

    private static void UseSegmentStart(ExpandableProjectile __instance, ref Vector3 __result)
    {
        if (__instance == terminalFront)
            __result = terminalStart;
        else if (TryLocalFront(__instance, out var start, out _))
            __result = __instance.startingPosition = start;
    }

    private static bool UseSegmentTip(ExpandableProjectile __instance, ref Vector3 __result)
    {
        if (!BandProjectileFlight.TryFrontSegment(__instance, out _, out var tip))
            return true;
        __result = tip;
        return false;
    }

    private static void KeepMovingCadence(ExpandableProjectile __instance, ref int __result)
    {
        if (__result > 1 && BandProjectileFlight.InFlight(__instance))
            __result = 1;
    }

    private static void KeepMoving(ExpandableProjectile __instance, ref bool __result)
    {
        if (!stopped(__instance) && BandProjectileFlight.InFlight(__instance))
            __result = true;
    }

    private static void StopAtFront(ExpandableProjectile __instance)
    {
        if (stopped(__instance))
            BandProjectileFlight.StopFront(__instance);
    }

    private static IEnumerable<CodeInstruction> KeepMinimumTravel(IEnumerable<CodeInstruction> instructions)
    {
        var field = AccessTools.DeclaredField(typeof(ExpandableProjectileDef), nameof(ExpandableProjectileDef.minDistanceToAffect));
        var body = instructions.ToList();
        var reads = body.Where(op => op.LoadsField(field)).ToArray();
        NativePatchContract.Require(AccessTools.DeclaredMethod(Front, "GetCellsToDamage"), reads.Length == 2, "Native minimum travel in both footprint passes");
        foreach (var read in reads)
            NativePatchContract.Replace(body, read, AccessTools.DeclaredMethod(typeof(BandProjectileFront), nameof(RemainingMinimum)));
        return body;
    }

    private static void BeginFootprint(ExpandableProjectile __instance, ref Vector3 start, ref Vector3 end,
        out (float Inbound, Projectile Front, Vector3 Start) __state)
    {
        __state = (footprintInbound, terminalFront, terminalStart);
        terminalFront = null;
        footprintInbound = BandProjectileFlight.FrontInboundDistance(__instance);
        if (__instance.def.reachMaxRangeAlways ||
            !BandProjectileFlight.TryFrontSegment(__instance, out _, out var tip) ||
            !BandProjectileFlight.TryEffectSegments(__instance, out var source, out var entrance, out var exit))
            return;

        var incoming = (entrance - source).Yto0();
        var direction = (tip - exit).Yto0().normalized;
        if (direction.MagnitudeHorizontalSquared() < 0.0001f)
            direction = incoming.normalized;
        if (direction.MagnitudeHorizontalSquared() < 0.0001f)
            return;

        // Ask VEF for its terminal footprint with the incoming horizontal distance included once.
        terminalFront = __instance;
        terminalStart = start = exit - direction * incoming.MagnitudeHorizontal();
        end = tip;
        footprintInbound = 0f;
    }

    private static void EndFootprint((float Inbound, Projectile Front, Vector3 Start) __state) =>
        (footprintInbound, terminalFront, terminalStart) = __state;

    private static float RemainingMinimum(ExpandableProjectileDef def) => def.minDistanceToAffect - footprintInbound;

    private static IEnumerable<CodeInstruction> KeepConeWidth(IEnumerable<CodeInstruction> instructions)
    {
        var distance = AccessTools.DeclaredMethod(typeof(Vector3), nameof(Vector3.Distance));
        var body = instructions.ToList();
        var reads = body.Where(op => op.Calls(distance)).ToArray();
        NativePatchContract.Require(distance, reads.Length == 2, "Growing front extent and width denominator");
        foreach (var read in reads)
            NativePatchContract.Replace(body, read, AccessTools.DeclaredMethod(typeof(BandProjectileFront), nameof(ConeDistance)),
                new CodeInstruction(OpCodes.Ldarg_0));
        return body;
    }

    private static float ConeDistance(Vector3 start, Vector3 tip, ExpandableProjectile shot)
    {
        float distance = Vector3.Distance(start, tip);
        if (shot != terminalFront && !shot.def.reachMaxRangeAlways &&
            BandProjectileFlight.TryEffectSegments(shot, out var source, out var entrance, out _))
            distance += (entrance - source).MagnitudeHorizontal();
        return distance;
    }
    private static void RestrictFootprint(ExpandableProjectile __instance, Map map, HashSet<IntVec3> __result)
    {
        if (TryLocalFront(__instance, out var start, out _) &&
            ABBands.CompOf(map) is { } bands)
        {
            int floor = bands.BandOf(start.ToIntVec3());
            var origin = start.ToIntVec3();
            var entry = origin;
            if (BandProjectileFlight.TryEffectSegments(__instance, out _, out _, out var exit) &&
                bands.BandOf(exit.ToIntVec3()) == floor)
                entry = exit.ToIntVec3();
            var incoming = entry - origin;
            // Keep the native width and exclude cells behind the actual exit.
            __result.RemoveWhere(cell => !cell.InBounds(map) || bands.InGutter(cell) ||
                bands.BandOf(cell) != floor || (cell.x - entry.x) * incoming.x + (cell.z - entry.z) * incoming.z < 0 ||
                (cell != entry && !GenSight.LineOfSight(entry, cell, map, true)));
        }
    }

    private static bool SkipEmptyDraw(ExpandableProjectile __instance) =>
        !TryLocalFront(__instance, out var start, out var tip) ||
        (tip - start).MagnitudeHorizontalSquared() > 0.0001f;

    private static IEnumerable<CodeInstruction> ProjectMesh(IEnumerable<CodeInstruction> instructions)
    {
        var body = NativePatchContract.ReplaceCall(instructions, typeof(BandProjectileFront), Draw, nameof(DrawFront),
            new CodeInstruction(OpCodes.Ldarg_0)).ToList();
        var length = AccessTools.DeclaredMethod(typeof(Vector3), nameof(Vector3.Distance));
        var distances = body.Where(op => op.Calls(length)).ToArray();
        NativePatchContract.Require(Draw, distances.Length == 2, "Growing mesh local length and width denominator");
        NativePatchContract.Replace(body, distances[1], AccessTools.DeclaredMethod(typeof(BandProjectileFront), nameof(MeshWidthDenominator)),
            new CodeInstruction(OpCodes.Ldarg_0));
        var destination = AccessTools.Field(typeof(Projectile), "destination");
        var fields = body.Where(op => op.LoadsField(destination) || op.LoadsField(destination, true)).ToArray();
        NativePatchContract.Require(Draw, fields.Length > 0, "Growing mesh uses the native terminal coordinate");
        foreach (var field in fields)
        {
            if (field.opcode == OpCodes.Ldflda)
            {
                // The native Vector3 component reads can use the value supplied on the stack.
                NativePatchContract.Require(Draw, body[body.IndexOf(field) + 1].opcode == OpCodes.Ldfld,
                    "Growing mesh Vector3 component read");
            }
            NativePatchContract.Replace(body, field, AccessTools.DeclaredMethod(typeof(BandProjectileFront), nameof(MeshDestination)));
        }
        return body;
    }

    private static readonly AccessTools.FieldRef<Projectile, Vector3> Destination =
        AccessTools.FieldRefAccess<Projectile, Vector3>("destination");

    private static float MeshWidthDenominator(Vector3 start, Vector3 end, ExpandableProjectile front)
    {
        if (!BandProjectileFlight.TryFrontSegment(front, out _, out var tip))
            return Vector3.Distance(start, end);

        float renderedLength = Vector3.Distance(start, tip.Yto0());
        if (!front.def.reachMaxRangeAlways &&
            BandProjectileFlight.TryReceivingFrontExtent(front, out float traveled, out float total))
        {
            // The native numerator is squared. Use the same length for the aperture
            // ratio even when StartingPosition retains a short heading at the exit.
            float ratio = renderedLength / traveled;
            return total * ratio * ratio;
        }

        float plannedLength = Vector3.Distance(start, end);
        return stopped(front) || front.doFinalAnimations || plannedLength <= 0.001f ? renderedLength : plannedLength;
    }

    private static Vector3 MeshDestination(ExpandableProjectile front) =>
        BandProjectileFlight.TrySegment(front, out _, out var end, out _) ? end : Destination(front);

    private static void DrawFront(Mesh mesh, Matrix4x4 matrix, Material material, int layer, ExpandableProjectile front)
    {
        if (TryLocalFront(front, out var start, out var tip))
            BandDraw.SubmitSpan(front, start, tip, mesh, matrix, material, layer, drawNative);
        else
            drawNative(mesh, matrix, material, layer);
    }
}
