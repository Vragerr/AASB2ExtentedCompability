using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AASB2ExtendedCompatibility;

internal static class NativeExitGeometry
{
    internal static void Install()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".logical-exit-geometry");
        try
        {
            foreach (var name in new[] { nameof(RCellFinder.TryFindBestExitSpot), nameof(RCellFinder.TryFindRandomExitSpot) })
                harmony.Patch(AccessTools.DeclaredMethod(typeof(RCellFinder), name),
                    transpiler: new HarmonyMethod(typeof(NativeExitGeometry), nameof(UseLogicalCandidate)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Map edges", "logical exit candidates", error);
        }
    }

    private static IEnumerable<CodeInstruction> UseLogicalCandidate(IEnumerable<CodeInstruction> code,
        ILGenerator generator, MethodBase original)
    {
        var body = code.ToList();
        bool nearest = original.Name == nameof(RCellFinder.TryFindBestExitSpot);
        var validate = AccessTools.DeclaredMethod(typeof(RCellFinder), "IsGoodDestinationFor",
            new[] { typeof(IntVec3), typeof(Pawn), typeof(bool) });
        var test = body.Single(op => op.Calls(validate));
        int testIndex = body.IndexOf(test);
        var candidate = body[testIndex - (nearest ? 4 : 3)];
        NativePatchContract.Require(original, candidate.IsLdloc() && body[testIndex - 1].LoadsConstant(1),
            "Native exit candidate before validation");
        var sample = generator.DeclareLocal(typeof(IntVec3));
        var side = generator.DeclareLocal(typeof(int));
        body.InsertRange(body.IndexOf(candidate) + 1, new[]
        {
            new CodeInstruction(OpCodes.Ldloc, sample),
            nearest ? new CodeInstruction(OpCodes.Ldc_I4_M1) : new CodeInstruction(OpCodes.Ldloc, side),
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(NativeExitGeometry), nameof(SurfaceCandidate))),
            new CodeInstruction(OpCodes.Dup), CodeInstruction.StoreLocal(candidate.LocalIndex())
        });
        if (nearest)
        {
            var roll = body.Single(op => op.operand is MethodInfo method &&
                method.DeclaringType == typeof(CellFinder) && method.Name == nameof(CellFinder.TryFindRandomCellNear));
            int i = body.IndexOf(roll);
            var sampled = body[i - 2];
            NativePatchContract.Require(original, sampled.opcode == OpCodes.Ldloca || sampled.opcode == OpCodes.Ldloca_S,
                "Exit sampler out cell");
            body.InsertRange(i + 1, new[] { CodeInstruction.LoadLocal(sampled.LocalIndex()), new CodeInstruction(OpCodes.Stloc, sample) });
        }
        else
        {
            void Capture(MethodInfo method, LocalBuilder local)
            {
                var call = body.Single(op => op.Calls(method));
                body.InsertRange(body.IndexOf(call) + 1, new[] { new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, local) });
            }
            Capture(AccessTools.DeclaredMethod(typeof(CellFinder), nameof(CellFinder.RandomCell), new[] { typeof(Map) }), sample);
            Capture(AccessTools.DeclaredMethod(typeof(Rand), nameof(Rand.RangeInclusive), new[] { typeof(int), typeof(int) }), side);
        }
        return body;
    }

    private static IntVec3 SurfaceCandidate(IntVec3 physical, IntVec3 sample, int side, Pawn pawn)
    {
        if (pawn?.Map is not Map map || pawn.Faction == Faction.OfPlayerSilentFail ||
            ABBands.CompOf(map) is not { Banded: true } bands)
            return physical;
        var bounds = bands.RectOfBand(bands.surfaceBand);
        if (!bounds.Contains(sample))
            return physical;

        return side switch
        {
            0 => new IntVec3(bounds.minX, 0, sample.z),
            1 => new IntVec3(bounds.maxX, 0, sample.z),
            2 => new IntVec3(sample.x, 0, bounds.minZ),
            3 => new IntVec3(sample.x, 0, bounds.maxZ),
            _ => ProjectToEdge(sample, bounds)
        };
    }

    private static IntVec3 ProjectToEdge(IntVec3 sample, CellRect bounds) => bounds.GetClosestEdge(sample).AsInt switch
    {
        0 => new IntVec3(sample.x, 0, bounds.maxZ),
        1 => new IntVec3(bounds.maxX, 0, sample.z),
        2 => new IntVec3(sample.x, 0, bounds.minZ),
        _ => new IntVec3(bounds.minX, 0, sample.z)
    };
}
