using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld.Planet;
using UnityEngine;
using VEF.Abilities;
using VEF.Weapons;
using Verse;

namespace AASB2ExtendedCompatibility;

internal static class PsycastLaunch
{
    private static readonly Type[] Parameters = { typeof(Thing), typeof(Vector3), typeof(LocalTargetInfo),
        typeof(LocalTargetInfo), typeof(ProjectileHitFlags), typeof(bool), typeof(Thing), typeof(ThingDef) };
    private static readonly MethodInfo Launch = AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.Launch), Parameters);
    private static readonly MethodInfo Stock = AccessTools.DeclaredMethod(typeof(Ability_ShootProjectile), "ShootProjectile",
        new[] { typeof(GlobalTargetInfo) });
    private static readonly FieldInfo[] RelaySlot = { Slot("lastCaster"), Slot("lastTargetCell"),
        Slot("lastTick"), Slot("lastSolution") };
    private static MethodInfo series;
    private static FieldInfo seriesTarget, seriesExtension;
    private static Type seriesPayload;

    private static FieldInfo Slot(string name) =>
        AccessTools.DeclaredField(typeof(ABCombatRelay), name) ?? throw new MissingFieldException("ABCombatRelay", name);

    internal static void Install(Harmony harmony)
    {
        if (Harmony.GetPatchInfo(Launch)?.Prefixes.Any(patch => patch.PatchMethod.DeclaringType?.FullName ==
            "AsAboveSoBelow.Patch_Projectile_ABCrossBandOrigin") != true)
            throw new InvalidOperationException("The original AASB2 projectile relay is absent.");
        Patch(harmony, Stock);
        BlockLinearCast(harmony, typeof(Ability_ShootProjectile));
    }

    private static void BlockLinearCast(Harmony harmony, Type worker) =>
        harmony.Patch(AccessTools.DeclaredMethod(worker, nameof(Ability.Cast), new[] { typeof(GlobalTargetInfo[]) }),
            prefix: PsycastMethods.Hook(typeof(PsycastLaunch), nameof(CheckLinearCast), Priority.First));

    private static bool CheckLinearCast(Ability __instance, GlobalTargetInfo[] __0)
    {
        if (!RequiresSameFloor(__instance))
            return true;
        var pawn = __instance.pawn;
        var bands = ABBands.CompOf(pawn?.Map);
        return bands?.Banded != true || __0.All(target => PsycastMethods.SameFloor(bands, pawn.Position, target.Cell));
    }

    internal static bool RequiresSameFloor(Ability ability) =>
        ability.def.GetModExtension<AbilityExtension_Projectile>()?.projectile is { thingClass: { } payload } shot &&
        (PsycastAreas.IsSustained(payload) || typeof(ExpandableProjectile).IsAssignableFrom(payload) &&
            (!SupportsFront(shot) || !HasLaunchSite(ability.GetType())));

    private static bool SupportsFront(ThingDef shot) =>
        BandProjectileFlight.Ready && BandProjectileFlight.Enabled && BandProjectileFront.Supports(shot);

    private static void Patch(Harmony harmony, MethodInfo body) =>
        harmony.Patch(body, transpiler: PsycastMethods.Hook(typeof(PsycastLaunch), nameof(UseOpening)));

    internal static void InstallContinuations(bool vpe, bool alpha)
    {
        if (alpha && !PsycastMethods.Feature("series", harmony =>
            {
                var worker = AccessTools.TypeByName("AlphaBehavioursAndEvents.Ability_ShootMultipleProjectile");
                if (worker?.Module.ModuleVersionId != new Guid("57b5c154-7d87-44c6-9ea6-815ae06ae1eb"))
                    throw new InvalidOperationException("Unverified Alpha projectile series.");
                seriesTarget = AccessTools.DeclaredField(worker, "targetVariable");
                seriesPayload = worker.Assembly.GetType("AlphaBehavioursAndEvents.Ability_MultipleProjectile_Extension", true);
                seriesExtension = AccessTools.DeclaredField(seriesPayload, "projectile");
                series = AccessTools.DeclaredMethod(worker, "ShootProjectile", new[] { typeof(GlobalTargetInfo) });
                Patch(harmony, series);
                Patch(harmony, AccessTools.DeclaredMethod(worker, "Tick"));
            }))
            series = null;
        if (vpe)
            PsycastMethods.Feature("sustained line guard", harmony =>
                BlockLinearCast(harmony, AccessTools.TypeByName("VanillaPsycastsExpanded.Ability_FrostRay")));
    }

    private static IEnumerable<CodeInstruction> UseOpening(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var body = instructions.ToList();
        var calls = body.Where(instruction => instruction.Calls(Launch)).ToArray();
        if (calls.Length != (original == Stock ? 4 : 2))
            throw new InvalidOperationException("Native projectile launch callsites changed.");
        foreach (var call in calls)
        {
            var arguments = original.Name == "Tick"
                ? new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, seriesTarget) }
                : new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1) };
            NativePatchContract.Replace(body, call, AccessTools.DeclaredMethod(typeof(PsycastLaunch), nameof(LaunchAtTarget)),
                arguments);
        }
        return body;
    }

    internal static bool CheckRoute(Ability ability, Map map, ABBandMap bands, IntVec3 from, IntVec3 to)
    {
        object seriesDef = seriesPayload == null ? null : ability.def.modExtensions?.FirstOrDefault(seriesPayload.IsInstanceOfType);
        var shot = seriesDef == null ? ability.def.GetModExtension<AbilityExtension_Projectile>()?.projectile :
            (ThingDef)seriesExtension.GetValue(seriesDef);
        if (ability is Ability_OrbitalStrike)
            return PsycastAreas.CheckOrbital(shot, bands, to);
        if (shot == null)
            return true;
        return PsycastMethods.Delivery && HasLaunchSite(ability.GetType()) && SafePayload(shot) &&
            Solve(ability, map, bands, from, to, out _);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, LaunchSite> launchSites = new();
    private sealed record LaunchSite(bool Valid);

    private static bool HasLaunchSite(Type worker)
    {
        var method = AccessTools.Method(worker, "ShootProjectile", new[] { typeof(GlobalTargetInfo) });
        if (method != null && (method.DeclaringType == Stock.DeclaringType || method.DeclaringType == series?.DeclaringType))
            return true;
        return launchSites.GetValue(worker, _ =>
        {
            if (method?.GetMethodBody() == null)
                return new(false);
            try
            {
                var code = PatchProcessor.GetOriginalInstructions(method);
                return new(code.Count(op => op.opcode == OpCodes.Call && op.Calls(Stock)) == 1 &&
                    code.All(op => op.Calls(Stock) || op.IsLdarg() || op.opcode == OpCodes.Isinst ||
                        op.opcode == OpCodes.Dup || op.opcode == OpCodes.Stfld || op.opcode == OpCodes.Nop ||
                        op.opcode == OpCodes.Ret || op.IsLdloc() || op.IsStloc()));
            }
            catch (Exception error) when (error is TypeLoadException or ArgumentException or MissingMemberException)
            {
                return new(false);
            }
        }).Valid;
    }

    internal static bool SafePayload(ThingDef shot) =>
        shot.projectile is { flyOverhead: false } &&
        (shot.projectile.explosionRadius <= 0f && shot.projectile.postExplosionGasType == null || PsycastAreas.ImpactReady) &&
        PsycastAreas.ContinuedSafely(shot.thingClass) &&
        (!typeof(ExpandableProjectile).IsAssignableFrom(shot.thingClass) || SupportsFront(shot)) &&
        shot.comps?.Any(comp => comp.compClass?.FullName == "DMS_Legion.CompExplosionOnProjectileDetonation") != true;

    private static bool Solve(Ability ability, Map map, ABBandMap bands, IntVec3 from, IntVec3 to, out ABShotSolution plan)
    {
        plan = default;
        return ABCombatV2.Enabled && OpenRoute(map, bands, from, to, ability.GetRangeForPawn(), out plan);
    }

    internal static bool OpenRoute(Map map, ABBandMap bands, IntVec3 from, IntVec3 to, float range, out ABShotSolution plan) =>
        ABShaft.TrySolve(map, from, to, range, 0f, false, out plan) &&
        BandDraw.ColumnOpen(map, bands, plan.opening, Math.Max(plan.rootBand, plan.targetBand), Math.Min(plan.rootBand, plan.targetBand));

    internal static void LaunchAtTarget(Projectile shot, Thing launcher, Vector3 origin, LocalTargetInfo used,
        LocalTargetInfo intended, ProjectileHitFlags flags, bool friendlyFire, Thing equipment, ThingDef cover,
        Ability ability, GlobalTargetInfo selected)
    {
        var map = launcher.Map;
        var bands = ABBands.CompOf(map);
        var from = origin.ToIntVec3();
        if (!PsycastMethods.Delivery || bands?.Banded != true ||
            PsycastMethods.SameFloor(bands, from, selected.Cell) && PsycastMethods.SameFloor(bands, from, used.Cell))
        {
            shot.Launch(launcher, origin, used, intended, flags, friendlyFire, equipment, cover);
            return;
        }
        if (selected.Map != map || !PsycastMethods.SameFloor(bands, selected.Cell, used.Cell) ||
            !SafePayload(shot.def) || !Solve(ability, map, bands, from, used.Cell, out var solution))
        {
            shot.Destroy();
            return;
        }

        var savedSlot = RelaySlot.Select(field => field.GetValue(null)).ToArray();
        try
        {
            ABCombatRelay.RecordSolution(launcher, used.Cell, solution);
            shot.Launch(launcher, origin, used, intended, flags, friendlyFire, equipment, cover);
            if (BandProjectileFlight.Carries(shot) || BandProjectileFlight.ReceivingOrigin(shot).ToIntVec3() == bands.Translate(solution.opening, solution.targetBand))
                PsycastAreas.Mark(shot);
            else if (!shot.Destroyed)
                shot.Destroy();
        }
        finally
        {
            for (int i = 0; i < RelaySlot.Length; i++)
                RelaySlot[i].SetValue(null, savedSlot[i]);
        }
    }
}
