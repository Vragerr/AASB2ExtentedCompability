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
    internal static class NativeTouchPerimeter
    {
        internal const string Owner = CompatibilityStatus.HarmonyId + ".touch-perimeter";
        [ThreadStatic] private static Thing touchTarget;

        static NativeTouchPerimeter()
        {
            if (!ModsConfig.IsActive("astryl.asabovesobelow2"))
                return;
            var harmony = new Harmony(Owner);
            try
            {
                var pather = AccessTools.TypeByName("AsAboveSoBelow.ABWormholePather");
                var router = pather?.Assembly.GetType("AsAboveSoBelow.ABWormhole");
                var segment = pather == null ? null : AccessTools.DeclaredMethod(pather, "TrySegment",
                    new[] { typeof(Pawn), typeof(LocalTargetInfo).MakeByRefType(), typeof(PathEndMode).MakeByRefType() });
                var touch = router == null ? null : AccessTools.DeclaredMethod(router, "TryGetTransitToTouch");
                var args = touch?.GetParameters();
                if (segment?.IsStatic != true || segment.ReturnType != typeof(bool) || touch?.IsStatic != true ||
                    touch.ReturnType != typeof(bool) || args.Length < 7 || args[0].ParameterType != typeof(Map) ||
                    args[2].ParameterType != typeof(IntVec3) || args[6].ParameterType != typeof(Pawn) ||
                    Harmony.GetPatchInfo(touch)?.Transpilers.Any() == true)
                    throw new InvalidOperationException("Native touch routing contract changed.");

                HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(NativeTouchPerimeter), name);
                harmony.Patch(touch, transpiler: Hook(nameof(ExpandNativeTouchLoop)));
                harmony.Patch(segment, prefix: Hook(nameof(EnterSegment)), finalizer: Hook(nameof(LeaveSegment)));
                if (!IntegrationStatus.Registered(touch, Owner) || !IntegrationStatus.Registered(segment, Owner))
                    throw new InvalidOperationException("Native touch perimeter did not register.");
            }
            catch (Exception error)
            {
                try { harmony.UnpatchAll(Owner); }
                catch (Exception rollback) { IntegrationStatus.NoteFailure("Native touch perimeter", "rollback", rollback); }
                IntegrationStatus.NoteFailure("Native touch perimeter", "routing", error);
                Log.Warning("[AASB2 Extended] Native touch perimeter unavailable: " + error.GetBaseException().Message);
            }
        }

        private static void EnterSegment(LocalTargetInfo __1, PathEndMode __2, out Thing __state)
        {
            __state = touchTarget;
            touchTarget = (__2 is PathEndMode.Touch or PathEndMode.ClosestTouch) &&
                __1.Thing is Building building && building.def.size != IntVec2.One ? building : null;
        }

        private static void LeaveSegment(Thing __state) => touchTarget = __state;

        private static IEnumerable<CodeInstruction> ExpandNativeTouchLoop(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var code = instructions.ToList();
            var adjacent = AccessTools.DeclaredField(typeof(GenAdj), nameof(GenAdj.AdjacentCells));
            var index = code.FindIndex(op => op.LoadsField(adjacent));
            var bound = code.FindIndex(op => op.opcode == OpCodes.Ldc_I4_8);
            if (index < 0 || bound <= index || code.Count(op => op.LoadsField(adjacent)) != 1 ||
                code.Count(op => op.opcode == OpCodes.Ldc_I4_8) != 1 || code[bound + 1].opcode != OpCodes.Clt)
                throw new InvalidOperationException("Expected a single eight-cell native touch loop.");

            var offsets = generator.DeclareLocal(typeof(IntVec3[]));
            code[index].opcode = OpCodes.Ldloc;
            code[index].operand = offsets;
            code[bound].opcode = OpCodes.Ldloc;
            code[bound].operand = offsets;
            code.InsertRange(bound + 1, new[] { new CodeInstruction(OpCodes.Ldlen), new CodeInstruction(OpCodes.Conv_I4) });
            code.InsertRange(0, new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Ldarg_S, (byte)6),
                new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(NativeTouchPerimeter), nameof(TouchOffsets))),
                new CodeInstruction(OpCodes.Stloc, offsets)
            });
            return code;
        }

        private static IntVec3[] TouchOffsets(Map map, IntVec3 center, Pawn pawn)
        {
            var thing = touchTarget;
            if (thing?.Spawned != true || thing.Map != map || pawn == null)
                return GenAdj.AdjacentCells;
            var footprint = thing.OccupiedRect();
            if (!footprint.Contains(center))
                return GenAdj.AdjacentCells;

            bool CanTouch(IntVec3 cell) => cell.InBounds(map) && !footprint.Contains(cell) &&
                BandCompatibility.SameFloor(map, center, cell) && cell.Walkable(map) && !cell.IsForbidden(pawn) &&
                ReachabilityImmediate.CanReachImmediate(cell, thing, map, PathEndMode.Touch, pawn);
            return TouchPerimeter.Offsets(center, footprint, CanTouch);
        }
    }
}
