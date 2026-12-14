using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace AASB2ExtendedCompatibility
{
    [StaticConstructorOnStartup]
    internal static class StairRoofCompatibility
    {
        [ThreadStatic] private static bool compactLanding;
        internal static bool Ready { get; }

        static StairRoofCompatibility()
        {
            if (!ModsConfig.IsActive("astryl.asabovesobelow2"))
                return;
            var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".stair-roof");
            try
            {
                var stairs = AccessTools.TypeByName("AsAboveSoBelow.Building_ABStairs2");
                var layout = stairs?.Assembly.GetType("AsAboveSoBelow.ABBandMap");
                if (layout == null || !typeof(Building).IsAssignableFrom(stairs))
                    throw new TypeLoadException("AASB2 stairs or band map");
                var establish = AccessTools.DeclaredMethod(stairs, "EstablishEnd", new[] { typeof(Map), layout, typeof(int) });
                var carve = AccessTools.DeclaredMethod(stairs, "CarveLanding", new[] { typeof(Map), layout, typeof(CellRect), typeof(int) });
                if (establish?.ReturnType != stairs || establish.IsStatic ||
                    carve?.ReturnType != typeof(void) || !carve.IsStatic ||
                    PatchProcessor.GetOriginalInstructions(establish).FindAll(op => op.Calls(carve)).Count != 1)
                    throw new InvalidOperationException("AASB2 stair landing contract changed.");

                harmony.Patch(carve, transpiler: Hook(nameof(ResizeLanding)));
                harmony.Patch(establish, prefix: Hook(nameof(BeforeEstablish)), finalizer: Hook(nameof(AfterEstablish)));
                Ready = IntegrationStatus.Registered(carve, harmony.Id) &&
                    IntegrationStatus.Registered(establish, harmony.Id);
                if (!Ready)
                    throw new InvalidOperationException("Stair roof hooks did not register.");
            }
            catch (Exception error)
            {
                harmony.UnpatchAll(harmony.Id);
                IntegrationStatus.NoteFailure("Compact stair roof", "AASB2 landing", error);
            }
        }

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(StairRoofCompatibility), name);

        private static void BeforeEstablish(Building __instance, out bool __state)
        {
            __state = compactLanding;
            compactLanding = CompatibilityStatus.FloorSettings?.CompactStairRoof == true &&
                __instance.def.defName is "AB2_StairsDown" or "AB2_StairsUp" or "AB2_GrandStairsDown" or
                    "AB2_GrandStairsUp" or "AB2_LadderDown" or "AB2_LadderUp";
        }

        private static void AfterEstablish(bool __state) => compactLanding = __state;

        private static IEnumerable<CodeInstruction> ResizeLanding(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var setFloor = AccessTools.DeclaredMethod(typeof(TerrainGrid), nameof(TerrainGrid.SetTerrain),
                new[] { typeof(IntVec3), typeof(TerrainDef) });
            var setRoof = AccessTools.DeclaredMethod(typeof(RoofGrid), nameof(RoofGrid.SetRoof),
                new[] { typeof(IntVec3), typeof(RoofDef) });
            int floor = code.FindIndex(op => op.Calls(setFloor)), roof = code.FindIndex(op => op.Calls(setRoof));
            if (floor < 1 || roof <= floor || code.FindAll(op => op.Calls(setFloor)).Count != 2 ||
                code.FindAll(op => op.Calls(setRoof)).Count != 1 ||
                code[floor - 1].operand is not System.Reflection.FieldInfo floorDef || floorDef.Name != "AB_RoofSurface" ||
                code[roof - 1].operand is not System.Reflection.FieldInfo roofDef || roofDef.Name != "RoofConstructed")
                throw new InvalidOperationException("AASB2 stair rooftop writes changed.");

            // Keep the native carve, fog reveal and underground floor. Filter only
            // the two coupled writes that create the upper platform and its roof.
            Replace(roof, nameof(SetLandingRoof), new CodeInstruction(OpCodes.Ldarg_0));
            Replace(floor, nameof(SetLandingFloor));
            return code;

            void Replace(int index, string helper, params CodeInstruction[] beforeFootprint)
            {
                var old = code[index];
                var loadFootprint = new CodeInstruction(OpCodes.Ldarg_2);
                var first = beforeFootprint.Length == 0 ? loadFootprint : beforeFootprint[0];
                first.labels.AddRange(old.labels);
                first.blocks.AddRange(old.blocks);
                code.RemoveAt(index);
                code.InsertRange(index, beforeFootprint);
                code.Insert(index + beforeFootprint.Length, loadFootprint);
                code.Insert(index + beforeFootprint.Length + 1,
                    new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(StairRoofCompatibility), helper)));
            }
        }

        private static bool WithinLanding(IntVec3 cell, CellRect footprint) =>
            !compactLanding || footprint.ExpandedBy(1).Contains(cell);

        private static void SetLandingFloor(TerrainGrid grid, IntVec3 upper, TerrainDef terrain, CellRect footprint)
        {
            if (WithinLanding(upper, footprint))
                grid.SetTerrain(upper, terrain);
        }

        private static void SetLandingRoof(RoofGrid grid, IntVec3 lower, RoofDef roof, Map map, CellRect footprint)
        {
            if (!compactLanding || !BandCompatibility.TryAdjacent(map, lower, true, out var upper) ||
                WithinLanding(upper, footprint))
                grid.SetRoof(lower, roof);
        }
    }
}
