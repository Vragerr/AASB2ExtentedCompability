using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace AASB2ExtendedCompatibility
{
    internal static class NativePatchContract
    {
        internal static void Require(MethodBase method, bool condition, string contract)
        {
            if (!condition)
                throw new InvalidOperationException(contract + ": " + method);
        }

        internal static void Check(MethodBase method)
        {
            var info = Harmony.GetPatchInfo(method);
            Require(method, info == null || info.Owners.Count == 0, "Competing patch");
        }

        internal static void RequireCalls(MethodBase method, MethodInfo called, int count, string contract) =>
            Require(method, method != null && called != null &&
                PatchProcessor.GetCurrentInstructions(method).Count(op => op.Calls(called)) == count, contract);

        internal static IEnumerable<CodeInstruction> ReplaceCall(IEnumerable<CodeInstruction> instructions,
            Type owner, MethodInfo original, string replacement, params CodeInstruction[] before)
        {
            var body = instructions.ToList();
            var site = body.Single(instruction => instruction.Calls(original));
            Replace(body, site, AccessTools.DeclaredMethod(owner, replacement), before);
            return body;
        }

        internal static void Replace(List<CodeInstruction> body, CodeInstruction site, MethodInfo replacement,
            params CodeInstruction[] before)
        {
            Require(replacement, replacement != null && site.blocks.Count == 0, "Replacement callsite");
            if (before.Length != 0)
            {
                before[0].MoveLabelsFrom(site);
                body.InsertRange(body.IndexOf(site), before);
            }
            site.opcode = System.Reflection.Emit.OpCodes.Call;
            site.operand = replacement;
        }
    }
}
