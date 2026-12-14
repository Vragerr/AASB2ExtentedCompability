using System;
using System.Runtime.CompilerServices;
using System.Linq;
using System.Reflection;
using RimWorld;
using AsAboveSoBelow;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility;

// These verbs operate on a single native planar path. Opening-aware targeting
// alone cannot make that path safe across the address space between floors.
internal static class BandDirectedVerbGuard
{
    private sealed record PlanarContract(bool Required);
    private static readonly ConditionalWeakTable<Type, PlanarContract> contracts = new();

    internal static void Install()
    {
        BandPlanarArea.Install();
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".directed-verb-guard");
        try
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Verb), nameof(Verb.TryStartCastOn),
                new[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo), typeof(bool), typeof(bool), typeof(bool), typeof(bool) }),
                prefix: new HarmonyMethod(typeof(BandDirectedVerbGuard), nameof(CheckCommit)) { priority = Priority.First });
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ABCombatV2), nameof(ABCombatV2.TrySolveWithin), new[] {
                typeof(Verb), typeof(IntVec3), typeof(LocalTargetInfo), typeof(float), typeof(float),
                typeof(ABShotSolution).MakeByRefType(), typeof(IntVec3).MakeByRefType(), typeof(IntVec3).MakeByRefType()
            }), prefix: new HarmonyMethod(typeof(BandDirectedVerbGuard), nameof(CheckSolve)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Directed weapon", "native cast safety", error);
        }
    }

    private static bool CheckCommit(Verb __instance, LocalTargetInfo castTarg) =>
        __instance.Caster is not { Map: { } map } caster || IsLocalOrSupported(__instance, caster.Position, castTarg, map) &&
        (!BandPlanarArea.Supports(__instance) || BandPlanarArea.CanStart(__instance, castTarg)) &&
        CeleTechTurrets.CanCommit(__instance, castTarg);

    private static bool CheckSolve(Verb verb, IntVec3 root, LocalTargetInfo targ, ref ABShotSolution sol,
        ref IntVec3 source, ref IntVec3 dest, ref bool __result)
    {
        if (IsLocalOrSupported(verb, root, targ, verb?.Caster?.Map))
            return true;
        sol = default;
        source = dest = IntVec3.Invalid;
        __result = false;
        return false;
    }

    private static bool IsLocalOrSupported(Verb verb, IntVec3 root, LocalTargetInfo target, Map map) =>
        !target.IsValid || map == null || ABBands.CompOf(map) is not { Banded: true } bands ||
        bands.BandOf(root) == bands.BandOf(target.Cell) || !contracts.GetValue(verb.GetType(), Detect).Required || BandPlanarArea.Supports(verb);

    private static PlanarContract Detect(Type type)
    {
        if (typeof(Verb_ShootBeam).IsAssignableFrom(type) ||
            AccessTools.PropertyGetter(type, "InterpolatedPosition")?.ReturnType == typeof(Vector3) &&
            AccessTools.Method(type, "CalculatePath") != null && AccessTools.Method(type, "TryCastShot") != null)
            return new(true);
        var area = AccessTools.Method(type, "AffectedCells", new[] { typeof(LocalTargetInfo) });
        var shot = AccessTools.Method(type, "TryCastShot");
        var spray = AccessTools.Field(typeof(ThingDefOf), nameof(ThingDefOf.IncineratorSpray));
        if (area == null || shot?.GetMethodBody() == null)
            return new(false);
        var body = PatchProcessor.GetOriginalInstructions(shot);
        return new(body.Any(op => op.LoadsField(spray)) && body.Any(op => op.operand is MethodInfo method &&
                method.DeclaringType == typeof(GenExplosion) && method.Name == nameof(GenExplosion.DoExplosion)));
    }
}
