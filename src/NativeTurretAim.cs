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

internal static class NativeTurretAim
{
    internal const string Package = "dubwise.rimatomics";
    internal const string Owner = CompatibilityStatus.HarmonyId + ".turret-aim";
    private static Type marauder;
    private static FieldInfo parentTurret;

    internal static void Install()
    {
        if (!ModsConfig.IsActive(Package))
            return;
        var harmony = new Harmony(Owner);
        try
        {
            var building = AccessTools.TypeByName("Rimatomics.Building_EnergyWeapon");
            var top = AccessTools.TypeByName("Rimatomics.Building_EnergyWeaponTop");
            marauder = AccessTools.TypeByName("Rimatomics.Building_Marauder");
            parentTurret = AccessTools.DeclaredField(top, "parentTurret");
            NativePatchContract.Require(null, marauder != null && building == marauder.BaseType &&
                parentTurret?.FieldType == building, "Native energy turret and top");
            harmony.Patch(AccessTools.DeclaredMethod(building, nameof(Building_Turret.OrderAttack), new[] { typeof(LocalTargetInfo) }),
                transpiler: Hook(nameof(OrderDistance)));
            harmony.Patch(AccessTools.DeclaredMethod(building, "InRange", Type.EmptyTypes),
                transpiler: Hook(nameof(CurrentDistance)));
            harmony.Patch(AccessTools.PropertyGetter(top, "TargetInSights"), transpiler: Hook(nameof(TurretAngle)));
            harmony.Patch(AccessTools.DeclaredMethod(top, "TurretTopTick", Type.EmptyTypes), transpiler: Hook(nameof(TurretAngle)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(Owner);
            IntegrationStatus.NoteFailure("Rimatomics turret aim", "native range and local rotation", error);
        }
    }

    private static HarmonyMethod Hook(string method) => new(typeof(NativeTurretAim), method);

    private static IEnumerable<CodeInstruction> OrderDistance(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
        ReplaceDistances(instructions, original, nameof(DirectedDistance), true);

    private static IEnumerable<CodeInstruction> CurrentDistance(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
        ReplaceDistances(instructions, original, nameof(DistanceToCurrent), false);

    private static IEnumerable<CodeInstruction> ReplaceDistances(IEnumerable<CodeInstruction> instructions, MethodBase original,
        string replacement, bool targetArgument)
    {
        var length = AccessTools.PropertyGetter(typeof(IntVec3), nameof(IntVec3.LengthHorizontal));
        var body = instructions.ToList();
        var reads = body.Where(op => op.Calls(length)).ToArray();
        NativePatchContract.Require(original, reads.Length == 2, "Native minimum and maximum range");
        foreach (var read in reads)
        {
            var owner = new CodeInstruction(OpCodes.Ldarg_0);
            var method = AccessTools.DeclaredMethod(typeof(NativeTurretAim), replacement);
            if (targetArgument)
                NativePatchContract.Replace(body, read, method, owner, new CodeInstruction(OpCodes.Ldarg_1));
            else
                NativePatchContract.Replace(body, read, method, owner);
        }
        return body;
    }

    private static IEnumerable<CodeInstruction> TurretAngle(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, typeof(NativeTurretAim),
            AccessTools.DeclaredMethod(typeof(Vector3Utility), nameof(Vector3Utility.AngleFlat), new[] { typeof(Vector3) }),
            nameof(DirectedAngle), new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, parentTurret));

    private static float DistanceToCurrent(ref IntVec3 delta, Building_Turret turret) =>
        DirectedDistance(ref delta, turret, turret.CurrentTarget);

    private static float DirectedDistance(ref IntVec3 delta, Building_Turret turret, LocalTargetInfo target)
    {
        if (!CrossesBands(turret, target, out var bands))
            return delta.LengthHorizontal;
        // The native caller still compares with the installed turret's actual min/max.
        return TryRoute(turret, target, bands, out var route) ? route.distance : float.PositiveInfinity;
    }

    private static float DirectedAngle(Vector3 delta, Building_Turret turret)
    {
        var target = turret.CurrentTarget;
        if (CrossesBands(turret, target, out var bands) && TryRoute(turret, target, bands, out var route))
            return (bands.Translate(route.opening, route.rootBand).ToVector3Shifted() - turret.DrawPos).AngleFlat();
        return delta.AngleFlat();
    }

    private static bool CrossesBands(Building_Turret turret, LocalTargetInfo target, out ABBandMap bands)
    {
        bands = null;
        return BandProjectileFlight.Enabled && BandProjectileFlight.Ready && ABCombatV2.Enabled && marauder.IsInstanceOfType(turret) &&
            target.IsValid && ABBands.CompOf(turret.Map) is { Banded: true } mapBands &&
            (bands = mapBands).BandOf(turret.Position) != bands.BandOf(target.Cell);
    }

    private static bool TryRoute(Building_Turret turret, LocalTargetInfo target, ABBandMap bands, out ABShotSolution route)
    {
        var verb = turret.AttackVerb;
        route = default;
        return verb?.verbProps != null &&
            ABCombatV2.TrySolve(verb, turret.Position, target, out route, ignoreRange: true) &&
            !route.overhead && route.opening.IsValid &&
            BandDraw.ColumnOpen(turret.Map, bands, route.opening, Math.Max(route.rootBand, route.targetBand),
                Math.Min(route.rootBand, route.targetBand));
    }
}
