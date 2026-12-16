using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld.Planet;
using VEF.Abilities;
using Verse;
using Verse.AI;

namespace AASB2ExtendedCompatibility;

internal static partial class PsycastCompatibility
{
    internal sealed record Pending(int Id, List<IntVec3> Centers);
    private static readonly ConditionalWeakTable<Job, Pending> remoteJobs = new();
    internal static void Mark(Job job, List<IntVec3> centers)
    {
        remoteJobs.Remove(job);
        remoteJobs.Add(job, new Pending(job.loadID, centers));
    }
    internal static Pending PendingJob(Job job) =>
        job != null && remoteJobs.TryGetValue(job, out var saved) && saved.Id == job.loadID ? saved : null;
}

internal static class PsycastCommit
{
    private static readonly Type[] Targets = { typeof(GlobalTargetInfo[]) };
    private static readonly Type ThisType = typeof(PsycastCommit);
    // CompAbilities derives from ThingComp. Keep its optional type out of static field metadata.
    private static readonly ConditionalWeakTable<ThingComp, PsycastCompatibility.Pending> loadedJobs = new();

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.DeclaredMethod(typeof(Ability), nameof(Ability.GetRangeForPawn)),
            prefix: PsycastMethods.Hook(ThisType, nameof(ResetInvalidTargetIndex), Priority.First));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(Ability), nameof(Ability.StartAbilityJob), Targets),
            prefix: PsycastMethods.Hook(ThisType, nameof(CheckStart)), postfix: PsycastMethods.Hook(ThisType, nameof(MarkStarted)));
        var closure = typeof(JobDriver_CastAbilityOnce).GetNestedType("<>c__DisplayClass5_0", AccessTools.all);
        harmony.Patch(AccessTools.DeclaredMethod(closure, "<MakeNewToils>b__2"),
            transpiler: PsycastMethods.Hook(ThisType, nameof(CheckCast)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(Verb_CastAbility), "TryCastShot"),
            transpiler: PsycastMethods.Hook(ThisType, nameof(CheckCast)));
    }

    private static void ResetInvalidTargetIndex(Ability __instance)
    {
        if (__instance.def?.targetModes is { Count: > 0 } modes && __instance.currentTargetingIndex >= modes.Count)
            __instance.currentTargetingIndex = -1;
    }

    private static bool CheckStart(Ability __instance, GlobalTargetInfo[] __0, out List<IntVec3> __state)
    {
        var pawn = __instance.pawn;
        var bands = ABBands.CompOf(pawn?.Map);
        __state = null;
        bool remote = bands?.Banded == true && !__instance.def.worldTargeting &&
            __0?.Any(target => !PsycastMethods.SameFloor(bands, pawn.Position, target.Cell)) == true;
        if (!remote)
            return true;
        if (PsycastLaunch.RequiresSameFloor(__instance))
            return false;
        __state = __instance.def.hasAoE ? __0.Select(target => target.Cell).ToList() : new List<IntVec3>();
        return __0.All(target => target.Map == pawn.Map && target.Cell.InBounds(pawn.Map) && !bands.InGutter(target.Cell));
    }

    private static void MarkStarted(Ability __instance, List<IntVec3> __state, bool __runOriginal)
    {
        var pawn = __instance.pawn;
        if (__state != null && __runOriginal && NativeJob(pawn.CurJob))
            PsycastCompatibility.Mark(pawn.CurJob, __state);
    }

    private static bool NativeJob(Job job) => job?.def.driverClass == typeof(JobDriver_CastAbilityOnce) ||
        job?.def.driverClass == typeof(JobDriver_GotoTargetAndCastAbilityOnce);

    private static bool CheckTarget(Ability ability, ABBandMap bands, GlobalTargetInfo target)
    {
        var pawn = ability.pawn;
        var map = pawn.Map;
        if (!target.IsValid || target.Map != map || !target.Cell.InBounds(map) || bands.InGutter(target.Cell) ||
            target.HasThing && !target.Thing.Spawned || target.Cell.Fogged(map))
            return false;
        if (PsycastMethods.SameFloor(bands, pawn.Position, target.Cell))
            return true;
        if (ability.def.requireLineOfSight && !ABShaft.TrySolve(map, pawn.Position, target.Cell, float.MaxValue, 0f, false, out _))
            return false;
        return PsycastLaunch.CheckRoute(ability, map, bands, pawn.Position, target.Cell) && PsycastAreas.CheckArea(ability, bands, target.Cell);
    }

    private static IEnumerable<CodeInstruction> CheckCast(IEnumerable<CodeInstruction> instructions,
        System.Reflection.MethodBase original)
    {
        var body = instructions.ToList();
        var native = AccessTools.DeclaredMethod(typeof(Ability), nameof(Ability.Cast), Targets);
        var sites = body.Where(instruction => instruction.Calls(native)).ToArray();
        bool verb = original.DeclaringType == typeof(Verb_CastAbility);
        if (sites.Length != (verb ? 1 : 2))
            throw new InvalidOperationException("VEF completion callsites changed.");
        foreach (var site in sites)
            NativePatchContract.Replace(body, site, AccessTools.DeclaredMethod(ThisType, verb ? nameof(TryCast) : nameof(CastFromJob)));
        if (verb)
        {
            int success = body.IndexOf(sites[0]) + 1;
            if (!body[success].LoadsConstant(1) || body[success].labels.Count != 0 || body[success].blocks.Count != 0)
                throw new InvalidOperationException("VEF verb success branch changed.");
            body.RemoveAt(success);
        }
        return body;
    }

    private static void CastFromJob(Ability ability, GlobalTargetInfo[] targets)
    {
        var tracker = ability.pawn.jobs;
        var casting = tracker.curJob;
        if (!TryCast(ability, targets) && tracker.curJob == casting)
            tracker.EndCurrentJob(JobCondition.Incompletable);
    }

    private static bool TryCast(Ability ability, GlobalTargetInfo[] targets)
    {
        var pawn = ability.pawn;
        var map = pawn?.Map;
        var bands = ABBands.CompOf(map);
        var job = pawn?.CurJob;
        var pending = PsycastCompatibility.PendingJob(job);
        if (bands?.Banded != true || ability.def.worldTargeting || !PsycastCompatibility.Ready ||
            pending == null && (targets == null || targets.All(target => PsycastMethods.SameFloor(bands, pawn.Position, target.Cell))))
        {
            ability.Cast(targets);
            return true;
        }
        try { return TryRemoteCast(ability, targets, bands, pawn, job, pending); }
        catch (Exception error)
        {
            Log.Error("[AASB2 Extended] Remote cast " + ability.def.defName + " failed: " + error);
            return false;
        }
    }

    private static bool TryRemoteCast(Ability ability, GlobalTargetInfo[] targets, ABBandMap bands, Pawn pawn, Job job, PsycastCompatibility.Pending pending)
    {
        var map = pawn.Map;
        if (targets is not { Length: > 0 } ||
            ability.def.jobDef?.driverClass == typeof(JobDriver_GotoTargetAndCastAbilityOnce) && (!PsycastMethods.Approach || job == null || !job.targetA.IsValid ||
                !PsycastMethods.SameFloor(bands, pawn.Position, job.targetA.Cell) ||
                pawn.Position.DistanceTo(job.targetA.Cell) > ability.def.distanceToTarget ||
                !GenSight.LineOfSight(pawn.Position, job.targetA.Cell, map, true)))
            return false;

        if (ability.def.hasAoE && pending != null)
        {
            var centers = pending.Centers ?? new List<IntVec3> { job.targetA.Cell };
            if (!PsycastMethods.Areas || centers.Any(cell =>
                !CheckTarget(ability, bands, new GlobalTargetInfo(cell, map))))
                return false;
            targets = targets.Where(target => target.Map == map && (!target.HasThing || target.Thing.Spawned) &&
                centers.Any(cell => PsycastMethods.SameFloor(bands, cell, target.Cell))).ToArray();
            if (targets.Length == 0)
                return false;
        }
        else if (!targets.All(target => CheckTarget(ability, bands, target)))
            return false;

        if (!ability.IsEnabledForPawn(out _))
            return false;
        PsycastAreas.Cast(ability, targets);
        return true;
    }

    internal static void InstallRecovery(Harmony harmony)
    {
        harmony.Patch(AccessTools.DeclaredMethod(typeof(CompAbilities), nameof(CompAbilities.PostExposeData)),
            postfix: PsycastMethods.Hook(ThisType, nameof(ScribeJob)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.ExposeData)),
            postfix: PsycastMethods.Hook(typeof(PsycastAreas), nameof(PsycastAreas.ScribeShot)));
    }

    private static void ScribeJob(CompAbilities __instance)
    {
        var pawn = __instance.parent as Pawn;
        if (Scribe.mode == LoadSaveMode.Saving && PsycastCompatibility.PendingJob(pawn?.CurJob) is { } pending)
        {
            int id = pending.Id;
            Scribe_Values.Look(ref id, "aasbext_nativeFloorCastJob", -1);
            var centers = pending.Centers;
            Scribe_Collections.Look(ref centers, "aasbext_nativeAreaCenters", LookMode.Value);
        }
        if (Scribe.mode == LoadSaveMode.LoadingVars)
        {
            int id = -1, compact = 0, legacy = 0;
            Scribe_Values.Look(ref id, "aasbext_nativeFloorCastJob", -1);
            Scribe_Values.Look(ref compact, "aasbext_compactVefCast", 0);
            Scribe_Values.Look(ref legacy, "aasbext_requiredVefCast", 0);
            if (id >= 0 || compact != 0 || legacy != 0)
            {
                List<IntVec3> centers = null;
                Scribe_Collections.Look(ref centers, "aasbext_nativeAreaCenters", LookMode.Value);
                loadedJobs.Add(__instance, new PsycastCompatibility.Pending(id, centers));
            }
        }
        if (Scribe.mode != LoadSaveMode.PostLoadInit || !loadedJobs.TryGetValue(__instance, out var marker))
            return;
        loadedJobs.Remove(__instance);
        LongEventHandler.ExecuteWhenFinished(() =>
        {
            var job = pawn?.CurJob;
            if (!NativeJob(job) || marker.Id >= 0 && marker.Id != job.loadID)
                return;
            if (PsycastMethods.Direct && __instance.currentlyCasting != null)
                PsycastCompatibility.Mark(job, marker.Centers);
            else
                pawn.jobs.EndCurrentJob(JobCondition.Incompletable);
        });
    }
}
