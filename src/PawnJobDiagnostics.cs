using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using Verse;
using Verse.AI;

namespace AASB2ExtendedCompatibility
{
    internal static class PawnJobDiagnostics
    {
        private const string Owner = CompatibilityStatus.HarmonyId + ".trace-pawn-jobs";
        private static Session active;
        private static FieldInfo stairRefusal;

        [DebugActionYielder]
        private static IEnumerable<DebugActionNode> DiagnosticActions()
        {
            string category = "AASBExt.Trace.Category".Translate();
            foreach (int seconds in new[] { 15, 30, 60, 120 })
                yield return new DebugActionNode($"Trace pawn — {seconds} seconds", DebugActionType.ToolMap,
                    () => PickPawn(seconds))
                {
                    category = category,
                    labelGetter = () => "AASBExt.Trace.Action".Translate(seconds),
                    visibilityGetter = () => Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null
                };
            yield return new DebugActionNode("Open diagnostics folder", DebugActionType.Action, DiagnosticReports.OpenFolder)
            {
                category = category,
                labelGetter = () => "AASBExt.Diagnostics.Open".Translate()
            };
        }

        private static void PickPawn(int seconds)
        {
            if (active != null)
            {
                DebugTools.curTool = null;
                Notify("AASBExt.Trace.Busy".Translate(), false);
                return;
            }
            var map = Find.CurrentMap;
            var cell = UI.MouseCell();
            if (map == null || !cell.InBounds(map))
                return;
            var pawns = new List<Pawn>();
            foreach (var thing in cell.GetThingList(map))
                if (thing is Pawn pawn && pawn.Spawned && !pawn.Dead)
                    pawns.Add(pawn);
            if (pawns.Count == 0)
                return;
            DebugTools.curTool = null;
            if (pawns.Count == 1)
            {
                Begin(pawns[0], seconds);
                return;
            }

            var options = new List<FloatMenuOption>(pawns.Count);
            foreach (var pawn in pawns)
                options.Add(new FloatMenuOption($"{pawn.LabelShortCap} ({pawn.ThingID})", () => Begin(pawn, seconds)));
            Find.WindowStack.Add(new FloatMenu(options));
        }

        private static void Begin(Pawn pawn, int seconds)
        {
            if (active != null || pawn?.Spawned != true || pawn.Dead || Current.Game?.tickManager == null)
                return;
            var harmony = new Harmony(Owner);
            try
            {
                VerifyPawnField(typeof(Pawn_JobTracker));
                VerifyPawnField(typeof(Pawn_PathFollower));
                Patch(typeof(Root), "Update", Type.EmptyTypes, typeof(void), postfix: nameof(Pulse));
                Patch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob),
                    new[] { typeof(Job), typeof(JobCondition), typeof(ThinkNode), typeof(bool), typeof(bool),
                        typeof(ThinkTreeDef), typeof(JobTag?), typeof(bool), typeof(bool), typeof(bool?),
                        typeof(bool), typeof(bool), typeof(bool) }, typeof(void), prefix: nameof(Start));
                Patch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob),
                    new[] { typeof(JobCondition), typeof(bool), typeof(bool) }, typeof(void), prefix: nameof(End));
                Patch(typeof(Pawn_PathFollower), nameof(Pawn_PathFollower.StartPath),
                    new[] { typeof(LocalTargetInfo), typeof(PathEndMode) }, typeof(void),
                    prefix: nameof(StartPath), postfix: nameof(PathResult));
                Patch(typeof(Pawn_PathFollower), "PatherArrived", Type.EmptyTypes, typeof(void), prefix: nameof(PathEnded));
                Patch(typeof(Pawn_PathFollower), "PatherFailed", Type.EmptyTypes, typeof(void), prefix: nameof(PathEnded));
                Patch(typeof(Reachability), nameof(Reachability.CanReach),
                    new[] { typeof(IntVec3), typeof(LocalTargetInfo), typeof(PathEndMode), typeof(TraverseParms) },
                    typeof(bool), postfix: nameof(Reach));
                Patch(typeof(ReservationManager), nameof(ReservationManager.CanReserve),
                    new[] { typeof(Pawn), typeof(LocalTargetInfo), typeof(int), typeof(int),
                        typeof(ReservationLayerDef), typeof(bool) }, typeof(bool), postfix: nameof(Reserve));
                Patch(typeof(ReservationManager), nameof(ReservationManager.Reserve),
                    new[] { typeof(Pawn), typeof(Job), typeof(LocalTargetInfo), typeof(int), typeof(int),
                        typeof(ReservationLayerDef), typeof(bool), typeof(bool), typeof(bool) },
                    typeof(bool), postfix: nameof(Reserved));
                if (ModsConfig.IsActive("astryl.asabovesobelow2"))
                {
                    var wormhole = AccessTools.TypeByName("AsAboveSoBelow.ABWormhole");
                    stairRefusal = wormhole == null ? null : AccessTools.DeclaredField(wormhole, "lastRefusal");
                    if (stairRefusal?.IsStatic != true || !stairRefusal.FieldType.IsEnum)
                        stairRefusal = null;
                    Patch(wormhole, "TryGetTransit",
                        new[] { typeof(Map), typeof(IntVec3), typeof(IntVec3), typeof(Pawn), typeof(Building_Door).MakeByRefType(),
                            typeof(Building_Door).MakeByRefType(), typeof(LocalTargetInfo) }, typeof(bool), postfix: nameof(Stairs));
                }

                active = new Session(pawn, seconds);
                SkiptechAutonomous.BeginNavigationTrace(pawn);
            }
            catch (Exception error)
            {
                active = null;
                try { harmony.UnpatchAll(Owner); }
                catch (Exception cleanup) { IntegrationStatus.NoteFailure("Pawn trace", "rollback", cleanup); }
                IntegrationStatus.NoteFailure("Pawn trace", "runtime contract", error);
                Notify("AASBExt.Trace.Unavailable".Translate(), false);
                return;
            }
            Notify("AASBExt.Trace.Started".Translate(pawn.LabelShortCap, seconds), true);

            void Patch(Type type, string name, Type[] arguments, Type result, string prefix = null, string postfix = null)
            {
                var method = type == null ? null : AccessTools.DeclaredMethod(type, name, arguments);
                if (method?.ReturnType != result)
                    throw new MissingMethodException(type?.FullName, name);
                harmony.Patch(method, prefix: Hook(prefix, Priority.First), postfix: Hook(postfix, Priority.Last));
                if (!IntegrationStatus.Registered(method, Owner))
                    throw new InvalidOperationException("Pawn trace hook did not register: " + name);
            }

            static HarmonyMethod Hook(string name, int priority) => name == null ? null :
                new HarmonyMethod(typeof(PawnJobDiagnostics), name)
                {
                    priority = priority,
                    before = priority == Priority.First
                        ? new[] { CompatibilityStatus.HarmonyId + ".skiptech-autonomous" } : null,
                    after = priority == Priority.Last
                        ? new[] { CompatibilityStatus.HarmonyId + ".skiptech-autonomous" } : null
                };

            static void VerifyPawnField(Type type)
            {
                if (AccessTools.DeclaredField(type, "pawn")?.FieldType != typeof(Pawn))
                    throw new MissingFieldException(type.FullName, "pawn");
            }
        }

        private static Session For(Pawn pawn)
        {
            var session = active;
            return session != null && pawn == session.Pawn && pawn.thingIDNumber == session.Id ? session : null;
        }

        private static void Pulse()
        {
            var session = active;
            if (session == null)
                return;
            var pawn = session.Pawn;
            var game = Current.Game;
            long time = Stopwatch.GetTimestamp();
            if (game != session.Game || game.tickManager == null || !game.Maps.Contains(session.Map))
            {
                Finish(session, "map unloaded");
                return;
            }
            var manager = game.tickManager;
            session.Clock.Sample(time, manager.Paused, manager.TicksGame);
            if (pawn.Dead)
                Finish(session, "pawn died");
            else if (!pawn.Spawned || pawn.Map != session.Map)
                Finish(session, "pawn no longer on the original map");
            else
            {
                session.Observe();
                if (session.Clock.Seconds >= session.Duration)
                    Finish(session, "requested duration reached");
            }
        }

        private static void Finish(Session session, string reason)
        {
            active = null;
            try { new Harmony(Owner).UnpatchAll(Owner); }
            catch (Exception error) { IntegrationStatus.NoteFailure("Pawn trace", "remove hooks", error); }

            double seconds = session.Clock.Seconds;
            int ticks = session.Clock.Ticks;
            var output = new StringBuilder("Pawn navigation trace")
                .AppendLine().Append("Pawn: ").Append(session.Name).Append(" / ").Append(session.Identity)
                .Append(" race=").Append(session.Race).Append(" kind=").Append(session.Kind)
                .AppendLine().Append("Map=").Append(session.Map.uniqueID)
                .Append(" start=").Append(session.Location).Append(" end=").Append(session.LastLocation)
                .AppendLine().Append("Reason: ").Append(reason)
                .Append(" partial=").Append(seconds < session.Duration)
                .AppendLine().Append($"requested={session.Duration}s active={seconds:F3}s ticks={ticks} TPS={(seconds > 0 ? ticks / seconds : 0):F1} from={session.Clock.StartTick} to={session.Clock.LastTick}")
                .AppendLine().Append($"StartPath={session.Paths} CanReach={session.Reaches} denied={session.ReachDenials} CanReserve={session.Reservations} denied={session.ReservationDenials}");
            session.AppendStationary(output);
            SkiptechAutonomous.AppendAndEndNavigationTrace(session.Pawn, output);
            bool saved = DiagnosticReports.Write("skiptech-navigation", output.ToString());
            Notify((saved ? "AASBExt.Trace.Saved" : "AASBExt.Diagnostics.Failed").Translate(), saved);
        }

        private static void Notify(string message, bool ok)
        {
            if (Current.ProgramState == ProgramState.Playing && Current.Game != null && Find.Archive != null)
                Messages.Message(message, ok ? MessageTypeDefOf.NeutralEvent : MessageTypeDefOf.RejectInput, false);
        }

        private static void Start(Pawn ___pawn, Job __0, JobCondition __1, ThinkNode __2, ThinkTreeDef __5)
        {
            if (For(___pawn) != null)
                SkiptechAutonomous.NoteJob(___pawn, $"tick {GenTicks.TicksGame} start {__0?.def?.defName}#{__0?.loadID} " +
                    $"previous={__1} cell={___pawn.Position} A={__0?.targetA} B={__0?.targetB} C={__0?.targetC} " +
                    $"giver={__2?.GetType().FullName} tree={__5?.defName}");
        }

        private static void End(Pawn ___pawn, JobCondition __0)
        {
            if (For(___pawn) == null)
                return;
            var job = ___pawn.CurJob;
            SkiptechAutonomous.NoteJob(___pawn, $"tick {GenTicks.TicksGame} end {job?.def?.defName}#{job?.loadID} " +
                $"condition={__0} cell={___pawn.Position} driver={___pawn.jobs.curDriver?.GetType().Name} " +
                $"toil={___pawn.jobs.curDriver?.CurToilIndex} moving={___pawn.pather.Moving} destination={___pawn.pather.Destination}");
        }

        private static void StartPath(Pawn ___pawn, LocalTargetInfo __0, PathEndMode __1)
        {
            if (For(___pawn) is not Session session)
                return;
            session.Paths++;
            SkiptechAutonomous.Note(___pawn, $"tick {GenTicks.TicksGame} StartPath {___pawn.Position} -> {__0} mode={__1}");
        }

        private static void PathResult(Pawn ___pawn, Pawn_PathFollower __instance)
        {
            if (For(___pawn) != null)
                SkiptechAutonomous.Note(___pawn, $"tick {GenTicks.TicksGame} path destination={__instance.Destination} moving={__instance.Moving}");
        }

        private static void PathEnded(Pawn ___pawn, MethodBase __originalMethod)
        {
            if (For(___pawn) != null)
                SkiptechAutonomous.Note(___pawn, $"tick {GenTicks.TicksGame} {__originalMethod.Name} destination={___pawn.pather.Destination}");
        }

        private static void Reach(IntVec3 __0, LocalTargetInfo __1, PathEndMode __2, TraverseParms __3, bool __result)
        {
            if (For(__3.pawn) is not Session session || !UnityData.IsInMainThread)
                return;
            session.Reaches++;
            if (!__result) session.ReachDenials++;
            var key = (__0, __1, __2, __result, GenTicks.TicksGame);
            if (session.LastReach == key)
                return;
            session.LastReach = key;
            SkiptechAutonomous.Note(__3.pawn, $"tick {GenTicks.TicksGame} CanReach {__0} -> {__1} mode={__2} result={__result}");
        }

        private static void Reserve(ReservationManager __instance, Pawn __0, LocalTargetInfo __1,
            int __2, int __3, ReservationLayerDef __4, bool __5, bool __result)
        {
            if (For(__0) is not Session session || !UnityData.IsInMainThread)
                return;
            session.Reservations++;
            if (!__result) session.ReservationDenials++;
            var key = (__1, __result, GenTicks.TicksGame);
            if (session.LastReserve == key)
                return;
            session.LastReserve = key;
            var other = !__result && !__5 && __1.IsValid && __0.Spawned
                ? __instance.FirstRespectedReserver(__1, __0, __4) : null;
            SkiptechAutonomous.Note(__0, $"tick {GenTicks.TicksGame} CanReserve {__1} result={__result} " +
                $"claimant on layer={other?.ThingID ?? "-"} layer={__4?.defName} maxPawns={__2} stack={__3} ignoreOthers={__5}");
        }

        private static void Reserved(Pawn __0, Job __1, LocalTargetInfo __2, bool __result)
        {
            if (For(__0) != null && UnityData.IsInMainThread)
                SkiptechAutonomous.NoteJob(__0, $"tick {GenTicks.TicksGame} Reserve {__2} job={__1?.loadID} result={__result}");
        }

        private static void Stairs(IntVec3 __1, IntVec3 __2, Pawn __3, Building_Door __4, Building_Door __5, bool __result)
        {
            if (For(__3) != null && UnityData.IsInMainThread)
                SkiptechAutonomous.Note(__3, $"tick {GenTicks.TicksGame} native stairs {__1} -> {__2} found={__result} entry={__4?.Position} exit={__5?.Position} refusal={(!__result ? stairRefusal?.GetValue(null) : null)}");
        }

        private sealed class Session
        {
            internal readonly Pawn Pawn;
            internal readonly Game Game;
            internal readonly Map Map;
            internal readonly int Id, Duration;
            internal readonly string Name, Identity, Race, Kind, Location;
            internal readonly PawnTraceClock Clock;
            internal int Paths, Reaches, ReachDenials, Reservations, ReservationDenials;
            internal (IntVec3, LocalTargetInfo, PathEndMode, bool, int)? LastReach;
            internal (LocalTargetInfo, bool, int)? LastReserve;
            private IntVec3 cell;
            private int level;
            private bool moving;
            private double stopStarted;
            private string stationaryJob;

            internal Session(Pawn pawn, int seconds)
            {
                Pawn = pawn;
                Map = pawn.Map;
                Game = Current.Game;
                Id = pawn.thingIDNumber;
                Duration = seconds;
                Name = pawn.LabelShortCap.ToString();
                Identity = pawn.ThingID;
                Race = pawn.def.defName;
                Kind = pawn.kindDef?.defName;
                cell = pawn.Position;
                level = BandCompatibility.Level(Map, cell);
                moving = pawn.pather.Moving;
                stationaryJob = pawn.CurJob?.def?.defName;
                Location = LastLocation;
                Clock = new PawnTraceClock(Stopwatch.GetTimestamp(), Game.tickManager.Paused, Game.tickManager.TicksGame);
            }

            internal string LastLocation => BandCompatibility.TryLocate(Map, cell, out var logical, out _)
                ? $"{cell} logical={logical} level={level}" : $"{cell} level={level}";

            internal void Observe()
            {
                if (cell != Pawn.Position)
                {
                    cell = Pawn.Position;
                    int floor = BandCompatibility.Level(Map, cell);
                    if (level != floor)
                    {
                        SkiptechAutonomous.NoteJob(Pawn, $"tick {Clock.LastTick} floor {level} -> {floor}, cell={cell}");
                        level = floor;
                    }
                }
                bool isMoving = Pawn.pather.Moving;
                if (moving == isMoving)
                    return;
                moving = isMoving;
                if (moving)
                    SkiptechAutonomous.NoteJob(Pawn, $"tick {Clock.LastTick} stationary {Clock.Seconds - stopStarted:F3}s job={stationaryJob}");
                else
                {
                    stopStarted = Clock.Seconds;
                    stationaryJob = Pawn.CurJob?.def?.defName;
                }
            }

            internal void AppendStationary(StringBuilder output)
            {
                if (!moving)
                    output.AppendLine().Append($"Stationary at end: {Clock.Seconds - stopStarted:F3}s job={stationaryJob}");
            }
        }
    }
}
