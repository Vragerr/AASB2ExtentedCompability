using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AASB2ExtendedCompatibility
{
    [StaticConstructorOnStartup]
    internal static class StairWeatherMask
    {
        private const string Owner = CompatibilityStatus.HarmonyId + ".stair-weather-mask";
        private static readonly Guid VerifiedAasb = new("2b17a38e-90bb-4621-8a32-bcf4fd445b98");
        private static Type stairs;
        internal static bool EnabledAtStartup { get; }
        internal static bool Ready { get; private set; }
        internal static string Failure { get; private set; }

        static StairWeatherMask()
        {
            EnabledAtStartup = CompatibilityStatus.FloorSettings?.EnableStairWeatherMask == true;
            if (EnabledAtStartup && ModsConfig.IsActive("astryl.asabovesobelow2"))
                LongEventHandler.ExecuteWhenFinished(Initialize);
        }

        private static void Initialize()
        {
            var harmony = new Harmony(Owner);
            try
            {
                stairs = AccessTools.TypeByName("AsAboveSoBelow.Building_ABStairs2");
                var generate = AccessTools.DeclaredMethod(typeof(SectionLayer_IndoorMask), "GenerateSectionLayer");
                if (stairs?.Module.ModuleVersionId != VerifiedAasb || !stairs.IsSubclassOf(typeof(Building_Door)) ||
                    !BandCompatibility.PortsReady || generate?.ReturnType != typeof(void) || !generate.IsStatic)
                    throw new InvalidOperationException("The AASB2 stair or indoor mask signature changed.");
                harmony.Patch(generate, transpiler: new HarmonyMethod(typeof(StairWeatherMask), nameof(UseIndoorQuad))
                    { priority = Priority.Last });
                if (!IntegrationStatus.Registered(generate, Owner))
                    throw new InvalidOperationException("The indoor mask patch did not register.");
                Ready = true;
            }
            catch (Exception error)
            {
                harmony.UnpatchAll(Owner);
                Failure = error.GetBaseException().Message;
                IntegrationStatus.NoteFailure("Stair weather mask", "indoor mask regeneration", error);
            }
        }

        private static IEnumerable<CodeInstruction> UseIndoorQuad(IEnumerable<CodeInstruction> instructions)
        {
            var body = instructions.ToList();
            var getRoom = body.Single(op => op.operand is MethodInfo method &&
                method.DeclaringType == typeof(GridsUtility) && method.Name == nameof(GridsUtility.GetRoom));
            var properRoom = AccessTools.PropertyGetter(typeof(Room), nameof(Room.ProperRoom));
            int room = body.IndexOf(getRoom);
            int proper = body.FindIndex(room, op => op.Calls(properRoom));
            if (room < 2 || proper != room + 5 || body[room - 1].opcode != OpCodes.Ldarg_0 ||
                !body[room - 2].IsLdloc() || body[proper + 1].opcode != OpCodes.Brtrue_S ||
                body[proper + 1].operand is not Label useIndoor ||
                body[room - 3].opcode != OpCodes.Brfalse_S ||
                body[room - 3].operand is not Label nativeIndoor ||
                !body.Any(op => op.labels.Contains(nativeIndoor) && op.labels.Contains(useIndoor)))
                throw new InvalidOperationException("The indoor mask room branch changed.");
            body[room - 3].opcode = OpCodes.Brfalse;
            int insert = room - 2;
            var loadCell = new CodeInstruction(body[insert].opcode, body[insert].operand);
            loadCell.labels.AddRange(body[insert].labels);
            body[insert].labels.Clear();
            body.InsertRange(insert, new[] {
                loadCell,
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(StairWeatherMask), nameof(UseIndoorMaskAt))),
                new CodeInstruction(OpCodes.Brtrue, useIndoor)
            });
            return body;
        }

        internal static bool UseIndoorMaskAt(IntVec3 cell, Map map)
        {
            if (stairs == null || cell.GetEdifice(map) is not Building building ||
                building.GetType() != stairs || !BandCompatibility.IsBanded(map))
                return false;
            foreach (var part in building.OccupiedRect().Cells)
            {
                if (!BandCompatibility.SameFloor(map, cell, part) || !map.roofGrid.Roofed(part) ||
                    map.terrainGrid.TerrainAt(part)?.defName == "AB_OpenAir")
                    return false;
                if (BandCompatibility.TryAdjacent(map, part, true, out var upper) &&
                    (map.terrainGrid.TerrainAt(upper)?.defName == BandCompatibility.GlassDeck ||
                        BandCompatibility.TryAperture(map, upper, out _)))
                    return false;
            }
            return true;
        }
    }
}
