using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace AASB2ExtendedCompatibility
{
    [StaticConstructorOnStartup]
    internal static class NativeTransitLegs
    {
        internal const string Owner = CompatibilityStatus.HarmonyId + ".transit-legs";
        private static bool ready;
        internal static bool RepairTraceReady { get; private set; }
        private const string TraceOwner = Owner + ".repair-trace";
        private static FieldInfo retries, target, mode;
        private static MethodInfo byValue, byRef;

        static NativeTransitLegs()
        {
            if (!ModsConfig.IsActive("astryl.asabovesobelow2"))
                return;
            var harmony = new Harmony(Owner);
            try
            {
                var pather = AccessTools.TypeByName("AsAboveSoBelow.ABWormholePather");
                var memo = pather == null ? null : AccessTools.DeclaredField(pather, "lastReal");
                var segment = pather == null ? null : AccessTools.DeclaredMethod(pather, "TrySegment",
                    new[] { typeof(Pawn), typeof(LocalTargetInfo).MakeByRefType(), typeof(PathEndMode).MakeByRefType() });
                var recover = pather == null ? null : AccessTools.DeclaredMethod(pather, "TryRecoverArrival");
                if (memo?.IsStatic != true || !memo.FieldType.IsGenericType ||
                    memo.FieldType.GetGenericTypeDefinition() != typeof(Dictionary<,>) || segment?.IsStatic != true ||
                    segment.ReturnType != typeof(bool) || recover?.ReturnType != typeof(bool))
                    throw new InvalidOperationException("Native route retry contract changed.");

                var args = memo.FieldType.GetGenericArguments();
                var leg = args[1];
                retries = AccessTools.DeclaredField(leg, "retries");
                target = AccessTools.DeclaredField(leg, "dest");
                mode = AccessTools.DeclaredField(leg, "peMode");
                var job = AccessTools.DeclaredField(leg, "job");
                if (args[0] != typeof(int) || !leg.IsValueType || retries?.FieldType != typeof(int) ||
                    target?.FieldType != typeof(LocalTargetInfo) || mode?.FieldType != typeof(PathEndMode) ||
                    job?.FieldType != typeof(Job) ||
                    !PatchProcessor.GetOriginalInstructions(recover).Any(op => op.LoadsField(retries)) ||
                    Harmony.GetPatchInfo(segment)?.Transpilers.Any(existing => existing.owner != Owner) == true)
                    throw new InvalidOperationException("Native real-leg fields or recovery changed.");

                var bridge = typeof(RetryBudget<>).MakeGenericType(leg);
                AccessTools.DeclaredMethod(bridge, "Bind").Invoke(null, new object[] { target, mode, retries });
                byValue = AccessTools.DeclaredMethod(bridge, "ReadValue");
                byRef = AccessTools.DeclaredMethod(bridge, "ReadAddress");
                var hook = AccessTools.DeclaredMethod(typeof(NativeTransitLegs), nameof(KeepRetriesForSameLeg));
                if (!IntegrationStatus.Registered(segment, Owner, hook))
                    harmony.Patch(segment, transpiler: new HarmonyMethod(hook));
                if (!IntegrationStatus.Registered(segment, Owner, hook))
                    throw new InvalidOperationException("Retry budget patch failed to register.");
                ready = true;
                InstallRepairTrace(segment, pather.Assembly);
            }
            catch (Exception error)
            {
                try { harmony.UnpatchAll(Owner); }
                catch (Exception rollback) { IntegrationStatus.NoteFailure("Native transit legs", "rollback", rollback); }
                IntegrationStatus.NoteFailure("Native transit legs", "recovery budget", error);
                Log.Warning("[AASB2 Extended] Native transit retry fix unavailable: " + error.GetBaseException().Message);
            }
        }

        private static void InstallRepairTrace(MethodInfo segment, Assembly assembly)
        {
            var harmony = new Harmony(TraceOwner);
            try
            {
                var router = assembly.GetType("AsAboveSoBelow.ABWormhole", true);
                var transit = AccessTools.DeclaredMethod(router, "TryGetTransit", new[] {
                    typeof(Map), typeof(IntVec3), typeof(IntVec3), typeof(Pawn),
                    typeof(Building_Door).MakeByRefType(), typeof(Building_Door).MakeByRefType(), typeof(LocalTargetInfo) });
                var end = AccessTools.DeclaredMethod(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.EndCurrentJob),
                    new[] { typeof(JobCondition), typeof(bool), typeof(bool) });
                if (transit?.ReturnType != typeof(bool) || !transit.IsStatic || end?.ReturnType != typeof(void))
                    throw new InvalidOperationException("Repair trace contract changed.");
                HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(NativeTransitLegs), name);
                harmony.Patch(segment, prefix: Hook(nameof(BeforeSegment)), postfix: Hook(nameof(AfterSegment)));
                harmony.Patch(transit, postfix: Hook(nameof(AfterTransit)));
                harmony.Patch(end, prefix: Hook(nameof(BeforeEnd)));
                if (new[] { segment, transit, end }.Any(method => !IntegrationStatus.Registered(method, TraceOwner)))
                    throw new InvalidOperationException("Repair trace hooks were not registered.");
                RepairTraceReady = true;
            }
            catch (Exception error)
            {
                try { harmony.UnpatchAll(TraceOwner); }
                catch (Exception rollback) { IntegrationStatus.NoteFailure("Repair trace", "rollback", rollback); }
                IntegrationStatus.NoteFailure("Repair trace", "registration", error);
            }
        }

        private static bool TraceRepair(Pawn pawn) => pawn?.CurJob?.def == JobDefOf.FixBrokenDownBuilding &&
            SkiptechAutonomous.IsTracing(pawn);

        private static void BeforeSegment(Pawn __0, LocalTargetInfo __1, PathEndMode __2, out bool __state)
        {
            __state = TraceRepair(__0);
            if (__state)
            {
                var job = __0.CurJob;
                SkiptechAutonomous.Note(__0, $"Repair: job={job.loadID} toil={__0.jobs.curDriver?.CurToilIndex} from={__0.Position} " +
                    $"target={__1} mode={__2} A={job.targetA} B={job.targetB} carry={__0.carryTracker?.CarriedThing?.def.defName}");
            }
        }

        private static void AfterSegment(Pawn __0, LocalTargetInfo __1, PathEndMode __2, bool __result, bool __state)
        {
            if (__state)
                SkiptechAutonomous.Note(__0, $"TrySegment={__result} resulting target={__1} mode={__2}");
        }

        private static void AfterTransit(IntVec3 __1, IntVec3 __2, Pawn __3, Building_Door __4, Building_Door __5, bool __result)
        {
            if (TraceRepair(__3))
                SkiptechAutonomous.Note(__3, $"TryGetTransit={__result} {__1} -> {__2} entry={__4?.Position} exit={__5?.Position}");
        }

        private static void BeforeEnd(Pawn ___pawn, JobCondition __0)
        {
            if (TraceRepair(___pawn))
                SkiptechAutonomous.Note(___pawn, $"EndCurrentJob={__0} job={___pawn.CurJob.loadID} toil={___pawn.jobs.curDriver?.CurToilIndex}");
        }

        private static IEnumerable<CodeInstruction> KeepRetriesForSameLeg(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var index = code.FindIndex(op => op.LoadsField(retries));
            bool Stores(FieldInfo field) => code.Skip(index + 1).Any(op => op.opcode == OpCodes.Stfld && Equals(op.operand, field));
            if (index < 1 || code.Count(op => op.LoadsField(retries)) != 1 || !Stores(target) || !Stores(mode) || !Stores(retries))
                throw new InvalidOperationException("Expected one retry carry-over before initializing the new leg.");
            var load = code[index - 1].opcode;
            bool address = load == OpCodes.Ldloca || load == OpCodes.Ldloca_S;
            if (!address && !load.Name.StartsWith("ldloc", StringComparison.Ordinal))
                throw new InvalidOperationException("Expected the previous leg to be loaded from a local.");
            var original = code[index];
            var dest = new CodeInstruction(OpCodes.Ldarg_1);
            dest.labels.AddRange(original.labels);
            dest.blocks.AddRange(original.blocks.FindAll(block => block.blockType != ExceptionBlockType.EndExceptionBlock));
            original.labels.Clear();
            original.blocks.RemoveAll(block => block.blockType != ExceptionBlockType.EndExceptionBlock);
            original.opcode = OpCodes.Call;
            original.operand = address ? byRef : byValue;
            code.Insert(index, dest);
            code.Insert(index + 1, new CodeInstruction(OpCodes.Ldarg_2));
            return code;
        }

        private static class RetryBudget<T> where T : struct
        {
            private static AccessTools.StructFieldRef<T, LocalTargetInfo> dest;
            private static AccessTools.StructFieldRef<T, PathEndMode> mode;
            private static AccessTools.StructFieldRef<T, int> retries;

            internal static void Bind(FieldInfo targetField, FieldInfo modeField, FieldInfo retryField)
            {
                dest = AccessTools.StructFieldRefAccess<T, LocalTargetInfo>(targetField);
                mode = AccessTools.StructFieldRefAccess<T, PathEndMode>(modeField);
                retries = AccessTools.StructFieldRefAccess<T, int>(retryField);
            }

            internal static int ReadValue(T old, ref LocalTargetInfo newDest, ref PathEndMode newMode) =>
                ReadAddress(ref old, ref newDest, ref newMode);

            internal static int ReadAddress(ref T old, ref LocalTargetInfo newDest, ref PathEndMode newMode) =>
                !ready || dest(ref old) == newDest && mode(ref old) == newMode ? retries(ref old) : 0;
        }
    }
}
