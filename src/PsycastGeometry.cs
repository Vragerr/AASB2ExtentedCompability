using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using AsAboveSoBelow;
using HarmonyLib;
using VEF.Abilities;
using Verse;
using Verse.AI;
using Ability = VEF.Abilities.Ability;

namespace AASB2ExtendedCompatibility;

internal static class PsycastGeometry
{
    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.DeclaredMethod(typeof(Ability), nameof(Ability.CanHitTarget),
            new[] { typeof(LocalTargetInfo), typeof(bool) }),
            transpiler: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(PsycastGeometry), nameof(AdjustRange))));
        if (PsycastMethods.Approach)
            harmony.Patch(AccessTools.DeclaredMethod(typeof(JobDriver_GotoTargetAndCastAbilityOnce), "<GotoToils>b__1_1"),
            transpiler: new HarmonyMethod(AccessTools.DeclaredMethod(typeof(PsycastGeometry), nameof(RequireArrival))));
    }

    private static IEnumerable<CodeInstruction> AdjustRange(IEnumerable<CodeInstruction> instructions)
    {
        var body = instructions.ToList();
        var distance = AccessTools.DeclaredMethod(typeof(IntVec3Utility), nameof(IntVec3Utility.DistanceTo),
            new[] { typeof(IntVec3), typeof(IntVec3) });
        var call = body.Single(instruction => instruction.Calls(distance));
        var range = AccessTools.Method(typeof(Ability), nameof(Ability.GetRangeForPawn));
        int resultStore = body.IndexOf(call) + 1;
        int rangeRead = body.FindIndex(instruction => instruction.Calls(range));
        // Bind to the distance local used by VEF's upper-range comparison.
        if (rangeRead <= resultStore + 2 || !body[resultStore].IsStloc() ||
            !body[rangeRead - 2].IsLdloc() || body[rangeRead - 2].LocalIndex() != body[resultStore].LocalIndex() ||
            body[rangeRead + 1].opcode.FlowControl != FlowControl.Cond_Branch)
            throw new InvalidOperationException("VEF target range comparison changed.");
        NativePatchContract.Replace(body, call, AccessTools.DeclaredMethod(typeof(PsycastGeometry), nameof(Distance)),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarga_S, (byte)2));
        return body;
    }

    private static float Distance(IntVec3 to, IntVec3 from, Ability ability, LocalTargetInfo target, ref bool sight)
    {
        var pawn = ability.pawn;
        var map = pawn?.Map;
        var bands = ABBands.CompOf(map);
        if (bands?.Banded != true || ability.def.worldTargeting || !target.IsValid ||
            target.HasThing && target.Thing.MapHeld != map || bands.BandOf(from) == bands.BandOf(to))
            return to.DistanceTo(from);
        if (PsycastLaunch.RequiresSameFloor(ability) || !to.InBounds(map) || bands.InGutter(to) || bands.InGutter(from))
            return float.PositiveInfinity;
        var driver = ability.def.jobDef?.driverClass;
        if (driver == typeof(JobDriver_GotoTargetAndCastAbilityOnce))
        {
            if (!PsycastMethods.Approach || !target.HasThing ||
                (ability.def.distanceToTarget <= 1.5f ? !ContactCell(pawn, target).IsValid : !pawn.CanReach(target, PathEndMode.Touch, Danger.Deadly)))
                return float.PositiveInfinity;
            sight = false;
            return 0.5f * ability.def.minRange + 0.5f * ability.GetRangeForPawn();
        }
        if (!PsycastMethods.Direct || driver != null && driver != typeof(JobDriver_CastAbilityOnce))
            return to.DistanceTo(from);
        if (sight && !ABShaft.TrySolve(map, from, to, float.MaxValue, 0f, false, out _))
            return float.PositiveInfinity;
        sight = false;
        return ABShaft.CrossBandDistance(bands, from, to);
    }

    private static IEnumerable<CodeInstruction> RequireArrival(IEnumerable<CodeInstruction> instructions)
    {
        var body = instructions.ToList();
        var advance = AccessTools.DeclaredMethod(typeof(JobDriver), nameof(JobDriver.ReadyForNextToil));
        var sites = body.Where(instruction => instruction.Calls(advance)).ToArray();
        if (sites.Length != 2)
            throw new InvalidOperationException("VEF contact transitions changed.");
        foreach (var site in sites)
        {
            site.opcode = OpCodes.Call;
            site.operand = AccessTools.DeclaredMethod(typeof(PsycastGeometry), nameof(Advance));
        }
        var start = AccessTools.DeclaredMethod(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.StartPath),
            new[] { typeof(LocalTargetInfo), typeof(PathEndMode) });
        var paths = body.Where(instruction => instruction.Calls(start)).ToArray();
        if (paths.Length != 2)
            throw new InvalidOperationException("VEF contact path callsites changed.");
        foreach (var path in paths)
            NativePatchContract.Replace(body, path, AccessTools.DeclaredMethod(typeof(PsycastGeometry), nameof(StartContactPath)),
                new CodeInstruction(OpCodes.Ldarg_0));
        return body;
    }

    private static void StartContactPath(Pawn_PathFollower pather, LocalTargetInfo target, PathEndMode mode, JobDriver driver)
    {
        if (mode == PathEndMode.Touch && BandCompatibility.IsOtherBand(driver.pawn.Map, driver.pawn.Position, target.Cell) &&
            ContactCell(driver.pawn, target) is { IsValid: true } adjacent)
            pather.StartPath(adjacent, PathEndMode.OnCell);
        else
            pather.StartPath(target, mode);
    }

    private static IntVec3 ContactCell(Pawn pawn, LocalTargetInfo target)
    {
        var map = pawn.Map;
        foreach (var offset in GenAdj.AdjacentCells)
        {
            var cell = target.Cell + offset;
            if (BandCompatibility.SameFloor(map, target.Cell, cell) && cell.Standable(map) && !cell.Fogged(map) &&
                GenSight.LineOfSight(cell, target.Cell, map, true) && pawn.CanReach(cell, PathEndMode.OnCell, Danger.Deadly))
                return cell;
        }
        return IntVec3.Invalid;
    }

    private static void Advance(JobDriver driver)
    {
        var pawn = driver.pawn;
        var target = driver.job.targetA;
        var bands = ABBands.CompOf(pawn.Map);
        if (bands?.Banded == true && target.IsValid && (!target.HasThing || target.Thing.MapHeld == pawn.Map) &&
            (bands.InGutter(target.Cell) || bands.BandOf(pawn.Position) != bands.BandOf(target.Cell)))
            driver.EndJobWith(JobCondition.Incompletable);
        else
            driver.ReadyForNextToil();
    }
}
