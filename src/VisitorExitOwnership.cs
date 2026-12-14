using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection.Emit;
using Verse.AI;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI.Group;

namespace AASB2ExtendedCompatibility;

internal static class VisitorExitOwnership
{
    internal static void Install()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".visitor-exit-ownership");
        try
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.ExitMap), new[] { typeof(bool), typeof(Rot4) }),
                prefix: new HarmonyMethod(typeof(VisitorExitOwnership), nameof(BeforeExit)) { priority = Priority.First },
                postfix: new HarmonyMethod(typeof(VisitorExitOwnership), nameof(AfterExit)) { priority = Priority.Last });
            var escort = typeof(LordToil_ExitMapAndEscortCarriers);
            harmony.Patch(AccessTools.DeclaredMethod(escort, "UpdateTraderDuty"),
                transpiler: new HarmonyMethod(typeof(VisitorExitOwnership), nameof(FindLiveTrader)));
            harmony.Patch(AccessTools.DeclaredMethod(escort, "GetClosestCarrier"),
                transpiler: new HarmonyMethod(typeof(VisitorExitOwnership), nameof(FindLiveCarrier)));
            harmony.Patch(AccessTools.DeclaredMethod(escort, nameof(LordToil.UpdateAllDuties)),
                postfix: new HarmonyMethod(typeof(VisitorExitOwnership), nameof(ReleaseDepartedEscort)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Game), nameof(Game.FinalizeInit)),
                postfix: new HarmonyMethod(typeof(VisitorExitOwnership), nameof(ReconcileLoadedGroups)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Visitor exit", "native Lord ownership", error);
        }
    }

    private static IEnumerable<CodeInstruction> FindLiveTrader(IEnumerable<CodeInstruction> code) =>
        NativePatchContract.ReplaceCall(code, typeof(VisitorExitOwnership),
            AccessTools.DeclaredMethod(typeof(TraderCaravanUtility), nameof(TraderCaravanUtility.FindTrader)),
            nameof(TraderForExit));

    private static IEnumerable<CodeInstruction> FindLiveCarrier(IEnumerable<CodeInstruction> code) =>
        NativePatchContract.ReplaceCall(code, typeof(VisitorExitOwnership),
            AccessTools.DeclaredMethod(typeof(TraderCaravanUtility), nameof(TraderCaravanUtility.GetTraderCaravanRole)),
            nameof(CarrierRoleForExit), new CodeInstruction(OpCodes.Ldarg_0));

    private static bool ActiveDeparture(Lord lord) =>
        lord?.LordJob is LordJob_TradeWithColony && ABBands.CompOf(lord.Map) is { Banded: true };

    private static Pawn TraderForExit(Lord lord)
    {
        if (!ActiveDeparture(lord))
            return TraderCaravanUtility.FindTrader(lord);
        return lord.ownedPawns.FirstOrDefault(pawn => pawn.Spawned && pawn.Map == lord.Map &&
            pawn.GetTraderCaravanRole() == TraderCaravanRole.Trader);
    }

    private static TraderCaravanRole CarrierRoleForExit(Pawn pawn, LordToil_ExitMapAndEscortCarriers toil) =>
        (!pawn.Spawned || pawn.Map != toil.Map) && ABBands.CompOf(toil.Map) is { Banded: true }
            ? TraderCaravanRole.None
            : pawn.GetTraderCaravanRole();

    private static void ReleaseDepartedEscort(Lord ___lord)
    {
        if (!ActiveDeparture(___lord))
            return;
        foreach (var member in ___lord.ownedPawns.ToArray())
        {
            if (member.Spawned && member.CurJob is { exitMapOnArrival: false } job &&
                job.targetA.Thing is Pawn target && target.MapHeld != member.Map &&
                (job.def == JobDefOf.FollowClose || job.def == JobDefOf.Goto) &&
                member.mindState?.duty?.focus.Thing != target)
                member.jobs.EndCurrentJob(JobCondition.Incompletable, startNewJob: false);
        }
    }
    private static void BeforeExit(Pawn __instance, out Lord __state)
    {
        __state = null;
        if (__instance is not { Spawned: true, Map: { } map } ||
            ABBands.CompOf(map) is not { Banded: true } || __instance.Faction == Faction.OfPlayerSilentFail)
            return;
        var lord = __instance.GetLord();
        if (lord?.LordJob is LordJob_TradeWithColony)
            __state = lord;
    }

    private static void AfterExit(Pawn __instance, Lord __state)
    {
        if (__state != null)
            NotifyIfFree(__state, __instance, Find.WorldPawns);
    }

    private static void ReconcileLoadedGroups(Game __instance)
    {
        var world = Find.WorldPawns;
        if (world == null)
            return;
        foreach (var map in __instance.Maps)
        {
            if (ABBands.CompOf(map) is not { Banded: true })
                continue;
            foreach (var lord in map.lordManager.lords.Where(lord => lord.LordJob is LordJob_TradeWithColony).ToArray())
                foreach (var pawn in lord.ownedPawns.ToArray())
                    NotifyIfFree(lord, pawn, world);
        }
    }

    private static void NotifyIfFree(Lord lord, Pawn pawn, WorldPawns world)
    {
        if (pawn is { SpawnedOrAnyParentSpawned: false, Dead: false, Destroyed: false } &&
            lord.ownedPawns.Contains(pawn) && world?.GetSituation(pawn) == WorldPawnSituation.Free)
            lord.Notify_PawnLost(pawn, PawnLostCondition.ExitedMap);
    }
}
