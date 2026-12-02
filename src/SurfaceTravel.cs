using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace AASB2ExtendedCompatibility
{
    [StaticConstructorOnStartup]
    internal static class SurfaceTravel
    {
        internal const string ExitOwner = CompatibilityStatus.HarmonyId + ".surface-exit";
        internal const string EntryOwner = CompatibilityStatus.HarmonyId + ".surface-animal-entry";
        internal const string PawnEntryOwner = CompatibilityStatus.HarmonyId + ".surface-pawn-entry";
        private static bool exitsReady, animalsReady, pawnEntryReady;
        private static FieldInfo entryValidatorMap;
        private static MethodInfo touchesEdge;
        private static Func<IntVec3, Pawn, bool, bool> goodDestination;
        private static Func<bool> crossLevelTravel;
        private static AccessTools.FieldRef<Reachability, Map> reachMap;

        static SurfaceTravel()
        {
            if (!ModsConfig.IsActive("astryl.asabovesobelow2") || !BandCompatibility.PortsReady)
                return;
            Install(ExitOwner, InstallExits);
            Install(EntryOwner, InstallAnimals);
            Install(PawnEntryOwner, InstallPawnEntry);
        }

        private static void Install(string owner, Action<Harmony> install)
        {
            var harmony = new Harmony(owner);
            try { install(harmony); }
            catch (Exception error)
            {
                try { harmony.UnpatchAll(owner); }
                catch (Exception rollback) { IntegrationStatus.NoteFailure(owner, "rollback", rollback); }
                IntegrationStatus.NoteFailure(owner, "surface travel", error);
                Log.Warning("[AASB2 Extended] " + owner + " unavailable: " + error.GetBaseException().Message);
            }
        }

        private static void InstallExits(Harmony harmony)
        {
            var canReachEdge = AccessTools.DeclaredMethod(typeof(ReachabilityUtility), nameof(ReachabilityUtility.CanReachMapEdge),
                new[] { typeof(Pawn) });
            var destination = AccessTools.DeclaredMethod(typeof(RCellFinder), "IsGoodDestinationFor",
                new[] { typeof(IntVec3), typeof(Pawn), typeof(bool) });
            var settings = AccessTools.PropertyGetter(AccessTools.TypeByName("AsAboveSoBelow.ABMod"), "Settings");
            var cross = settings == null ? null : AccessTools.DeclaredField(settings.ReturnType, "crossLevelTravel");
            var best = AccessTools.DeclaredMethod(typeof(RCellFinder), nameof(RCellFinder.TryFindBestExitSpot),
                new[] { typeof(Pawn), typeof(IntVec3).MakeByRefType(), typeof(TraverseMode), typeof(bool) });
            var random = AccessTools.DeclaredMethod(typeof(RCellFinder), nameof(RCellFinder.TryFindRandomExitSpot),
                new[] { typeof(Pawn), typeof(IntVec3).MakeByRefType(), typeof(TraverseMode) });
            var positive = AccessTools.DeclaredMethod(typeof(Trigger_PawnCanReachMapEdge), "ActivateOn",
                new[] { typeof(Lord), typeof(TriggerSignal) });
            var negative = AccessTools.DeclaredMethod(typeof(Trigger_PawnCannotReachMapEdge), "ActivateOn",
                new[] { typeof(Lord), typeof(TriggerSignal) });
            if (destination?.ReturnType != typeof(bool) || !destination.IsStatic ||
                best?.ReturnType != typeof(bool) || !best.IsStatic || random?.ReturnType != typeof(bool) || !random.IsStatic ||
                canReachEdge?.ReturnType != typeof(bool) || !canReachEdge.IsStatic || settings?.IsStatic != true ||
                cross?.FieldType != typeof(bool) || cross.IsStatic || settings.ReturnType.IsValueType)
                throw new InvalidOperationException("Exit and cross-level travel contracts changed.");

            goodDestination = destination.CreateDelegate<Func<IntVec3, Pawn, bool, bool>>();
            crossLevelTravel = (Func<bool>)AccessTools.DeclaredMethod(typeof(SurfaceTravel), nameof(BindCrossLevel))
                .MakeGenericMethod(settings.ReturnType).Invoke(null, new object[] { settings, cross });
            RequireSingleCall(positive, canReachEdge);
            RequireSingleCall(negative, canReachEdge);
            Patch(harmony, best, nameof(BestExit), false);
            Patch(harmony, random, nameof(RandomExit), false);
            Patch(harmony, positive, nameof(VisitTrigger), true);
            Patch(harmony, negative, nameof(VisitTrigger), true);
            exitsReady = true;
        }

        private static Func<bool> BindCrossLevel<T>(MethodInfo property, FieldInfo field) where T : class
        {
            var settings = property.CreateDelegate<Func<T>>();
            var cross = AccessTools.FieldRefAccess<T, bool>(field);
            return () => settings() is T value && cross(value);
        }

        private static void InstallAnimals(Harmony harmony)
        {
            var tick = AccessTools.DeclaredMethod(typeof(WildAnimalSpawner), "WildAnimalSpawnerTick", Type.EmptyTypes);
            var reach = AccessTools.DeclaredMethod(typeof(Reachability), nameof(Reachability.CanReachMapEdge),
                new[] { typeof(IntVec3), typeof(TraverseParms) });
            if (tick?.ReturnType != typeof(void) || reach?.ReturnType != typeof(bool) ||
                AccessTools.DeclaredField(typeof(Reachability), "map")?.FieldType != typeof(Map))
                throw new InvalidOperationException("Wild animal entry contract changed.");

            var validator = PatchProcessor.GetOriginalInstructions(tick)
                .Where(op => op.opcode == OpCodes.Ldftn)
                .Select(op => op.operand as MethodInfo)
                .SingleOrDefault(method => method?.DeclaringType == typeof(WildAnimalSpawner) &&
                    method.ReturnType == typeof(bool) && method.GetParameters().Select(parameter => parameter.ParameterType)
                        .SequenceEqual(new[] { typeof(IntVec3) }) &&
                    PatchProcessor.GetOriginalInstructions(method).Any(op => op.Calls(reach)));
            RequireSingleCall(validator, reach);
            reachMap = AccessTools.FieldRefAccess<Reachability, Map>("map");
            Patch(harmony, validator, nameof(AnimalValidator), true);
            animalsReady = true;
        }

        private static void InstallPawnEntry(Harmony harmony)
        {
            var entry = AccessTools.DeclaredMethod(typeof(RCellFinder), nameof(RCellFinder.TryFindRandomPawnEntryCell),
                new[] { typeof(IntVec3).MakeByRefType(), typeof(Map), typeof(float), typeof(bool), typeof(Predicate<IntVec3>) });
            touchesEdge = AccessTools.PropertyGetter(typeof(District), nameof(District.TouchesMapEdge));
            var reachColony = AccessTools.DeclaredMethod(typeof(Reachability), nameof(Reachability.CanReachColony),
                new[] { typeof(IntVec3) });
            if (entry?.ReturnType != typeof(bool) || touchesEdge?.ReturnType != typeof(bool) ||
                reachColony?.ReturnType != typeof(bool))
                throw new InvalidOperationException("Pawn-entry contract changed.");
            var validator = PatchProcessor.GetOriginalInstructions(entry)
                .Where(op => op.opcode == OpCodes.Ldftn)
                .Select(op => op.operand as MethodInfo)
                .SingleOrDefault(method => method?.DeclaringType?.DeclaringType == typeof(RCellFinder) &&
                    !method.IsStatic && method.ReturnType == typeof(bool) &&
                    method.GetParameters().Select(parameter => parameter.ParameterType)
                        .SequenceEqual(new[] { typeof(IntVec3) }) &&
                    PatchProcessor.GetOriginalInstructions(method).Any(op => op.Calls(reachColony)));
            RequireSingleCall(validator, touchesEdge);
            entryValidatorMap = AccessTools.DeclaredField(validator.DeclaringType, "map");
            if (entryValidatorMap?.FieldType != typeof(Map) || entryValidatorMap.IsStatic)
                throw new InvalidOperationException("Pawn-entry validator map field changed.");
            Patch(harmony, validator, nameof(PawnEntryValidator), true);
            pawnEntryReady = true;
        }

        private static IEnumerable<CodeInstruction> PawnEntryValidator(IEnumerable<CodeInstruction> instructions)
        {
            var body = instructions.ToList();
            var hit = body.Single(op => op.Calls(touchesEdge));
            int index = body.IndexOf(hit);
            var cell = new CodeInstruction(OpCodes.Ldarg_1);
            cell.labels.AddRange(hit.labels);
            cell.blocks.AddRange(hit.blocks.FindAll(block => block.blockType != ExceptionBlockType.EndExceptionBlock));
            hit.labels.Clear();
            hit.blocks.RemoveAll(block => block.blockType != ExceptionBlockType.EndExceptionBlock);
            body.InsertRange(index, new[] { cell, new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldfld, entryValidatorMap) });
            hit.opcode = OpCodes.Call;
            hit.operand = AccessTools.DeclaredMethod(typeof(SurfaceTravel), nameof(EntryDistrictReachesEdge));
            return body;
        }

        private static bool EntryDistrictReachesEdge(District district, IntVec3 cell, Map map) =>
            district != null && (district.TouchesMapEdge ||
                pawnEntryReady && BandCompatibility.TrySurface(map, out var surface) && IsPerimeter(surface, cell));

        private static void RequireSingleCall(MethodInfo target, MethodInfo called)
        {
            if (target?.ReturnType != typeof(bool) || called == null ||
                PatchProcessor.GetOriginalInstructions(target).Count(op => op.Calls(called)) != 1)
                throw new InvalidOperationException("Physical-edge reachability call is missing or ambiguous.");
        }

        private static void Patch(Harmony harmony, MethodInfo target, string name, bool transpiler)
        {
            var patch = AccessTools.DeclaredMethod(typeof(SurfaceTravel), name);
            if (transpiler && Harmony.GetPatchInfo(target)?.Transpilers.Any(existing => existing.owner != harmony.Id) == true)
                throw new InvalidOperationException("Another transpiler changes " + target.Name);
            if (!IntegrationStatus.Registered(target, harmony.Id, patch))
                harmony.Patch(target, postfix: transpiler ? null : new HarmonyMethod(patch) { priority = Priority.Last },
                    transpiler: transpiler ? new HarmonyMethod(patch) : null);
            if (!IntegrationStatus.Registered(target, harmony.Id, patch))
                throw new InvalidOperationException("Patch registration failed: " + target.Name);
        }

        private static IEnumerable<CodeInstruction> VisitTrigger(IEnumerable<CodeInstruction> instructions)
        {
            var native = AccessTools.DeclaredMethod(typeof(ReachabilityUtility), nameof(ReachabilityUtility.CanReachMapEdge),
                new[] { typeof(Pawn) });
            var body = instructions.ToList();
            var hit = body.Single(op => op.Calls(native));
            hit.opcode = OpCodes.Call;
            hit.operand = AccessTools.DeclaredMethod(typeof(SurfaceTravel), nameof(VisitorCanReachEdge));
            return body;
        }

        private static bool VisitorCanReachEdge(Pawn pawn) =>
            pawn.CanReachMapEdge() || ((pawn.GetLord()?.LordJob is LordJob_VisitColony or LordJob_TradeWithColony) &&
                TryExit(pawn, TraverseMode.ByPawn, false, out _));

        private static void BestExit(Pawn __0, ref IntVec3 __1, TraverseMode __2, bool __3, ref bool __result)
        {
            if (!__result && TryExit(__0, __2, __3, out var cell))
            {
                __1 = cell;
                __result = true;
            }
        }

        private static void RandomExit(Pawn __0, ref IntVec3 __1, TraverseMode __2, ref bool __result) =>
            BestExit(__0, ref __1, __2, false, ref __result);

        private static bool TryExit(Pawn pawn, TraverseMode mode, bool canBash, out IntVec3 cell)
        {
            cell = IntVec3.Invalid;
            if (!exitsReady || pawn?.Spawned != true || pawn.Faction == Faction.OfPlayerSilentFail ||
                !BandCompatibility.TrySurface(pawn.Map, out var bounds))
                return false;
            var map = pawn.Map;
            if (!bounds.Contains(pawn.Position) && !crossLevelTravel())
                return false;
            var grid = map.exitMapGrid;
            if (grid == null)
                return false;
            var origin = pawn.Position;
            if (BandCompatibility.TryLocate(map, origin, out var local, out _))
                origin = new IntVec3(bounds.minX + local.x, 0, bounds.minZ + local.z);
            return TrySelect(bounds, origin, candidate =>
                candidate.InBounds(map) && (!grid.MapUsesExitGrid || grid.IsExitCell(candidate)) &&
                goodDestination(candidate, pawn, true) &&
                pawn.CanReach(candidate, PathEndMode.OnCell, Danger.Deadly, canBash, false, mode), out cell);
        }

        internal static bool IsPerimeter(CellRect bounds, IntVec3 cell) => bounds.Contains(cell) &&
            (cell.x == bounds.minX || cell.x == bounds.maxX || cell.z == bounds.minZ || cell.z == bounds.maxZ);

        internal static bool TrySelect(CellRect bounds, IntVec3 start, Predicate<IntVec3> eligible, out IntVec3 cell)
        {
            cell = IntVec3.Invalid;
            long score = long.MaxValue;
            foreach (var candidate in bounds.EdgeCells)
            {
                long dx = candidate.x - (long)start.x, dz = candidate.z - (long)start.z;
                long distance = dx * dx + dz * dz;
                if (distance < score && eligible(candidate))
                {
                    cell = candidate;
                    score = distance;
                }
            }
            return cell.IsValid;
        }

        private static IEnumerable<CodeInstruction> AnimalValidator(IEnumerable<CodeInstruction> instructions)
        {
            var native = AccessTools.DeclaredMethod(typeof(Reachability), nameof(Reachability.CanReachMapEdge),
                new[] { typeof(IntVec3), typeof(TraverseParms) });
            var body = instructions.ToList();
            var hit = body.Single(op => op.Calls(native));
            hit.opcode = OpCodes.Call;
            hit.operand = AccessTools.DeclaredMethod(typeof(SurfaceTravel), nameof(AnimalCanReachEdge));
            return body;
        }

        private static bool AnimalCanReachEdge(Reachability reach, IntVec3 cell, TraverseParms parms)
        {
            if (!animalsReady)
                return reach.CanReachMapEdge(cell, parms);
            if (reach.CanReachMapEdge(cell, parms))
                return true;
            var map = reachMap(reach);
            return BandCompatibility.TrySurface(map, out var bounds) && IsPerimeter(bounds, cell) &&
                cell.Standable(map) && cell.GetRegion(map, RegionType.Set_Passable) is Region region &&
                region.Allows(parms, true);
        }
    }
}