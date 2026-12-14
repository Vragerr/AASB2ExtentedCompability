using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;
using Verse.AI;

namespace AASB2ExtendedCompatibility
{
    [StaticConstructorOnStartup]
    internal static class NativeTransitLegs
    {
        internal const string Owner = CompatibilityStatus.HarmonyId + ".transit-legs";
        private static bool ready;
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
            }
            catch (Exception error)
            {
                try { harmony.UnpatchAll(Owner); }
                catch (Exception rollback) { IntegrationStatus.NoteFailure("Native transit legs", "rollback", rollback); }
                IntegrationStatus.NoteFailure("Native transit legs", "recovery budget", error);
                Log.Warning("[AASB2 Extended] Native transit retry fix unavailable: " + error.GetBaseException().Message);
            }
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
