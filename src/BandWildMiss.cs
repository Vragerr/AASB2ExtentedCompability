using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using AsAboveSoBelow;
using HarmonyLib;
using Verse;

namespace AASB2ExtendedCompatibility;

// Keep the native random sample and band clamp. Only the subsequent LOS walk
// needs the receiving end of the actual route.
internal static class BandWildMiss
{
    private static readonly MethodInfo Miss = AccessTools.DeclaredMethod(typeof(ShootLine), nameof(ShootLine.ChangeDestToMissWild));
    private static AccessTools.FieldRef<Thing> pendingCaster;
    private static AccessTools.FieldRef<IntVec3> pendingTarget;
    [ThreadStatic] private static (Map Map, IntVec3 Source, IntVec3 Exit) walk;

    internal static void Install()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projectile-wild-miss");
        try
        {
            var verb = AccessTools.DeclaredMethod(typeof(Verb_LaunchProjectile), "TryCastShot");
            NativePatchContract.Require(Miss, Harmony.GetPatchInfo(Miss)?.Owners.Contains("astryl.asabovesobelow") == true,
                "AASB2 wild-miss band clamp");
            pendingCaster = AccessTools.StaticFieldRefAccess<Thing>(AccessTools.DeclaredField(typeof(ABCombatRelay), "lastCaster"));
            pendingTarget = AccessTools.StaticFieldRefAccess<IntVec3>(AccessTools.DeclaredField(typeof(ABCombatRelay), "lastTargetCell"));
            HarmonyMethod Hook(string name) => new(typeof(BandWildMiss), name) { priority = Priority.Last };
            harmony.Patch(Miss, transpiler: Hook(nameof(UseReceivingWalk)));
            harmony.Patch(verb, transpiler: Hook(nameof(ScopeMiss)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Projectile accuracy", "receiving-side wild miss", error);
            return;
        }
        InstallOverrides(GenTypes.AllSubclasses(typeof(Verb_LaunchProjectile)), new Harmony(harmony.Id + ".overrides"));
    }

    internal static void InstallOverrides(IEnumerable<Type> types, Harmony harmony)
    {
        var launch = AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.Launch), BandProjectileFlight.LaunchArguments);
        var hook = new HarmonyMethod(typeof(BandWildMiss), nameof(ScopeMiss)) { priority = Priority.Last };
        foreach (var type in types)
        {
            MethodInfo body = null;
            try
            {
                body = AccessTools.DeclaredMethod(type, "TryCastShot", Type.EmptyTypes);
                if (body?.GetMethodBody() == null)
                    continue;
                var code = PatchProcessor.GetOriginalInstructions(body);
                if (code.Count(op => op.Calls(Miss)) == 1 && code.Any(op => op.Calls(launch)))
                    harmony.Patch(body, transpiler: hook);
            }
            catch (Exception error)
            {
                // A foreign body may contain an obsolete game reference. Leave the stock pair installed.
                if (body != null && Harmony.GetPatchInfo(body)?.Owners.Contains(harmony.Id) == true)
                {
                    try { harmony.Unpatch(body, HarmonyPatchType.Transpiler, harmony.Id); }
                    catch (Exception rollback) { IntegrationStatus.NoteFailure("Projectile accuracy", type.FullName + " cleanup", rollback); }
                }
                IntegrationStatus.NoteFailure("Projectile accuracy", body?.ToString() is string name ?
                    type.FullName + "." + name : type.FullName, error);
            }
        }
    }

    private static IEnumerable<CodeInstruction> ScopeMiss(IEnumerable<CodeInstruction> code) =>
        NativePatchContract.ReplaceCall(code, typeof(BandWildMiss), Miss, nameof(Resolve),
            new CodeInstruction(OpCodes.Ldarg_0));

    private static IEnumerable<CodeInstruction> UseReceivingWalk(IEnumerable<CodeInstruction> code)
    {
        var body = code.ToList();
        var dest = AccessTools.DeclaredField(typeof(ShootLine), "dest");
        var sight = AccessTools.DeclaredMethod(typeof(ShootLeanUtility), "CellCanSeeCell");
        int sightIndex = body.FindIndex(op => op.Calls(sight));
        int sample = body.FindIndex(op => op.StoresField(dest));
        NativePatchContract.Require(Miss, sample >= 0 && sightIndex > sample &&
            body.Count(op => op.Calls(sight)) == 1 && body.Take(sightIndex).Count(op => op.StoresField(dest)) == 1 &&
            body[sample].blocks.Count == 0 && body[sample + 1].labels.Count == 0 && body[sample + 1].blocks.Count == 0,
            "Native wild-miss sample before cover walk");
        body.InsertRange(sample + 1, new[]
        {
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldarg_3),
            new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(BandWildMiss), nameof(BeginReceivingWalk)))
        });
        return body;
    }

    internal static bool MatchesPending(Thing caster, IntVec3 target) =>
        caster != null && pendingCaster != null && pendingTarget != null &&
        pendingCaster() == caster && pendingTarget() == target;
    internal static void Resolve(ref ShootLine line, float aim, bool overhead, Map map, Verb_LaunchProjectile verb)
    {
        var prior = walk;
        walk = default;
        var source = line.Source;
        var expectedSource = source;
        try
        {
            if (!overhead && BandProjectileFlight.Ready && BandProjectileFlight.Enabled && ABCombatV2.Enabled &&
                map != null && verb.Caster is { } caster && caster.Map == map &&
                MatchesPending(caster, verb.CurrentTarget.Cell) && line.Dest.InBounds(map) &&
                ABBands.CompOf(map) is { Banded: true } bands &&
                bands.BandOf(source) == bands.BandOf(caster.Position) &&
                bands.BandOf(line.Dest) != bands.BandOf(source) &&
                ABCombatRelay.TryPeekSolutionFor(bands.BandOf(source), out var route) &&
                !route.overhead && route.targetBand == bands.BandOf(line.Dest) && route.opening.IsValid &&
                BandDraw.ColumnOpen(map, bands, route.opening,
                    Math.Max(route.rootBand, route.targetBand), Math.Min(route.rootBand, route.targetBand)) &&
                verb.Projectile is { thingClass: { } type, projectile: { flyOverhead: false } } payload &&
                BandProjectileFlight.HasNativeTrajectory(type) &&
                (BandProjectileHoming.Component == null || payload.comps?.Any(comp =>
                    BandProjectileHoming.Component.IsAssignableFrom(comp.compClass)) != true))
            {
                expectedSource = bands.Translate(source, route.targetBand);
                walk = (map, expectedSource, bands.Translate(route.opening, route.targetBand));
            }
            line.ChangeDestToMissWild(aim, overhead, map);
            if (walk.Map != null && line.Source == walk.Exit)
                line = new ShootLine(expectedSource, line.Dest);
        }
        finally { walk = prior; }
    }

    private static void BeginReceivingWalk(ref ShootLine line, Map map)
    {
        if (walk.Map != null && walk.Map == map && line.Source == walk.Source && line.Dest.InBounds(map) &&
            ABBands.CompOf(map) is { } bands && !bands.InGutter(line.Dest) &&
            bands.BandOf(line.Dest) == bands.BandOf(walk.Exit))
            line = new ShootLine(walk.Exit, line.Dest);
    }
}
