using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace AASB2ExtendedCompatibility
{
    [StaticConstructorOnStartup]
    internal static class MonolynColumns
    {
        internal const string Package = "asel.monolynrace";
        internal const string Owner = CompatibilityStatus.HarmonyId + ".monolyn-columns";
        private static Type distributor;
        private static bool ready;
        private static MethodInfo difference, horizontalLength, distance, radiusCheck, radial;

        static MonolynColumns()
        {
            if (!ModsConfig.IsActive(Package) || !ModsConfig.IsActive("astryl.asabovesobelow2") ||
                !BandCompatibility.PortsReady)
                return;
            var harmony = new Harmony(Owner);
            try
            {
                distributor = AccessTools.TypeByName("ASEL.CompLightDistributor");
                var assembly = distributor?.Assembly ?? throw new InvalidOperationException("Distributor component missing.");
                var receiver = assembly.GetType("ASEL.CompLightReceiver");
                var props = assembly.GetType("ASEL.CompProperties_LightDistributor");
                if (!typeof(ThingComp).IsAssignableFrom(distributor) || !typeof(ThingComp).IsAssignableFrom(receiver) ||
                    !typeof(CompProperties).IsAssignableFrom(props) ||
                    AccessTools.Field(props, "distributeRadius")?.FieldType != typeof(float) ||
                    !new[] { "InformationRelayNode", "InformationRelayNodeBuilder", "MNLighthouse" }
                        .Any(name => DefDatabase<ThingDef>.GetNamedSilentFail(name)?.comps?.Any(comp =>
                            comp.compClass == distributor && props.IsInstanceOfType(comp)) == true))
                    throw new InvalidOperationException("Monolyn radius or distributor Def contract changed.");

                difference = Require(typeof(IntVec3), "op_Subtraction", typeof(IntVec3), true, typeof(IntVec3), typeof(IntVec3));
                horizontalLength = Require(typeof(IntVec3), "get_LengthHorizontalSquared", typeof(int), false);
                distance = Require(typeof(IntVec3Utility), "DistanceTo", typeof(float), true, typeof(IntVec3), typeof(IntVec3));
                radiusCheck = Require(typeof(IntVec3), "InHorDistOf", typeof(bool), false, typeof(IntVec3), typeof(float));
                radial = Require(typeof(GenRadial), "RadialDistinctThingsAround", typeof(IEnumerable<Thing>), true,
                    typeof(IntVec3), typeof(Map), typeof(float), typeof(bool));

                foreach (var type in new[] { receiver, assembly.GetType("ASEL.CompLightBuilder"), assembly.GetType("ASEL.CompTeleport") })
                {
                    if (!typeof(ThingComp).IsAssignableFrom(type))
                        throw new InvalidOperationException("Monolyn closest-component caller changed.");
                    var nearest = Require(type, "FindClosestBuildingWithComp", typeof(Building), false, typeof(IntVec3), typeof(Map));
                    if (!nearest.IsGenericMethodDefinition || nearest.GetGenericArguments().Length != 1)
                        throw new InvalidOperationException("Expected a generic Monolyn closest-component lookup.");
                    Patch(harmony, nearest.MakeGenericMethod(distributor), nameof(ClosestDistance));
                }
                foreach (string name in new[] { "RegisterReceiver", "RegisterReceiverNoSound" })
                    Patch(harmony, Require(distributor, name, typeof(void), false, receiver), nameof(RegistrationDistance));
                Patch(harmony, Require(distributor, "Reconnect", typeof(void), false), nameof(ReconnectDistance));
                Patch(harmony, Require(receiver, "RegisterWithLightDistributors", typeof(void), false), nameof(DiscoverDistributors));
                ready = true;
                InstallManualTargeting();
            }
            catch (Exception error)
            {
                try { harmony.UnpatchAll(Owner); }
                catch (Exception rollback) { IntegrationStatus.NoteFailure("Monolyn distributors", "rollback", rollback); }
                IntegrationStatus.NoteFailure("Monolyn distributors", "connection topology", error);
                Log.Warning("[AASB2 Extended] Monolyn vertical links unavailable: " + error.GetBaseException().Message);
            }
        }

        private static void InstallManualTargeting()
        {
            var harmony = new Harmony(Owner + ".manual");
            try
            {
                var gizmos = Require(distributor, nameof(ThingComp.CompGetGizmosExtra), typeof(IEnumerable<Gizmo>), false);
                var validator = distributor.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
                    .Where(method => method.Name.StartsWith("<" + gizmos.Name + ">", StringComparison.Ordinal) &&
                        method.ReturnType == typeof(bool) &&
                        method.GetParameters() is { Length: 1 } parameters && parameters[0].ParameterType == typeof(TargetInfo))
                    .Single(method => PatchProcessor.GetOriginalInstructions(method).Count(op => op.Calls(distance)) == 1);
                Patch(harmony, validator, nameof(ManualTargetDistance));
            }
            catch (Exception error)
            {
                try { harmony.UnpatchAll(harmony.Id); }
                catch (Exception rollback) { IntegrationStatus.NoteFailure("Monolyn manual link", "rollback", rollback); }
                IntegrationStatus.NoteFailure("Monolyn manual link", "native target validator", error);
            }
        }

        private static IEnumerable<CodeInstruction> ManualTargetDistance(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            Replace(code, distance, nameof(ManualDistance), 1, OpCodes.Ldarg_0, OpCodes.Ldarg_1);
            return code;
        }

        private static float ManualDistance(IntVec3 first, IntVec3 second, ThingComp source, TargetInfo target)
        {
            var map = source.parent.Map;
            if (map == null || target.Thing?.Map != map)
                return first.DistanceTo(second);
            var delta = ConnectionDelta(first, second, map);
            if (delta.y == 0)
                return first.DistanceTo(second);
            return source.parent.Faction == target.Thing.Faction ? (float)Math.Sqrt(LengthSquared(ref delta)) :
                float.PositiveInfinity;
        }

        private static MethodInfo Require(Type type, string name, Type returns, bool isStatic, params Type[] args)
        {
            var method = AccessTools.DeclaredMethod(type, name, args);
            if (method?.ReturnType != returns || method.IsStatic != isStatic)
                throw new MissingMethodException(type.FullName, name);
            return method;
        }

        private static void Patch(Harmony harmony, MethodInfo target, string name)
        {
            var hook = AccessTools.DeclaredMethod(typeof(MonolynColumns), name);
            if (Harmony.GetPatchInfo(target)?.Transpilers.Any(existing => existing.owner != harmony.Id) == true)
                throw new InvalidOperationException("Another transpiler changes " + target.Name);
            if (!IntegrationStatus.Registered(target, harmony.Id, hook))
                harmony.Patch(target, transpiler: new HarmonyMethod(hook));
            if (!IntegrationStatus.Registered(target, harmony.Id, hook))
                throw new InvalidOperationException("Patch registration failed: " + target.Name);
        }

        private static IEnumerable<CodeInstruction> ClosestDistance(IEnumerable<CodeInstruction> instructions)
        {
            var body = instructions.ToList();
            var sub = body.FindIndex(op => op.Calls(difference));
            var length = body.FindIndex(op => op.Calls(horizontalLength));
            if (sub < 0 || length <= sub || body.Count(op => op.Calls(difference)) != 1 ||
                body.Count(op => op.Calls(horizontalLength)) != 1)
                throw new InvalidOperationException("Monolyn closest-building metric changed.");
            Replace(body, horizontalLength, nameof(LengthSquared), 1);
            Replace(body, difference, nameof(ConnectionDelta), 1, OpCodes.Ldarg_2);
            return body;
        }

        private static IEnumerable<CodeInstruction> RegistrationDistance(IEnumerable<CodeInstruction> instructions)
        {
            var body = instructions.ToList();
            Replace(body, distance, nameof(LinkDistance), 1, OpCodes.Ldarg_0, OpCodes.Ldarg_1);
            return body;
        }

        private static IEnumerable<CodeInstruction> ReconnectDistance(IEnumerable<CodeInstruction> instructions)
        {
            var body = instructions.ToList();
            Replace(body, radiusCheck, nameof(InRange), 2, OpCodes.Ldarg_0);
            return body;
        }

        private static IEnumerable<CodeInstruction> DiscoverDistributors(IEnumerable<CodeInstruction> instructions)
        {
            var body = instructions.ToList();
            Replace(body, radial, nameof(FindDistributors), 1, OpCodes.Ldarg_0);
            return body;
        }

        private static void Replace(List<CodeInstruction> body, MethodInfo target, string helper, int expected, params OpCode[] args)
        {
            if (body.Count(op => op.Calls(target)) != expected)
                throw new InvalidOperationException("Monolyn call count changed: " + target.Name);
            var replacement = AccessTools.DeclaredMethod(typeof(MonolynColumns), helper);
            for (int i = body.Count - 1; i >= 0; i--)
            {
                var old = body[i];
                if (!old.Calls(target))
                    continue;
                if (args.Length != 0)
                {
                    var prefix = args.Select(op => new CodeInstruction(op)).ToList();
                    prefix[0].labels.AddRange(old.labels);
                    prefix[0].blocks.AddRange(old.blocks.FindAll(block => block.blockType != ExceptionBlockType.EndExceptionBlock));
                    old.labels.Clear();
                    old.blocks.RemoveAll(block => block.blockType != ExceptionBlockType.EndExceptionBlock);
                    body.InsertRange(i, prefix);
                }
                old.opcode = OpCodes.Call;
                old.operand = replacement;
            }
        }

        internal static IntVec3 ConnectionDelta(IntVec3 first, IntVec3 second, Map map)
        {
            if (ready && map != null && !BandCompatibility.SameFloor(map, first, second) &&
                BandCompatibility.TryLocate(map, first, out var a, out int bandA) &&
                BandCompatibility.TryLocate(map, second, out var b, out int bandB) && bandA != bandB)
                return new IntVec3(a.x - b.x, bandA - bandB, a.z - b.z);
            return new IntVec3(first.x - second.x, 0, first.z - second.z);
        }

        private static int LengthSquared(ref IntVec3 delta) => delta.LengthHorizontalSquared + delta.y * delta.y;

        private static float LinkDistance(IntVec3 first, IntVec3 second, ThingComp distributorComp, ThingComp receiverComp)
        {
            var map = distributorComp.parent.Map;
            if (map == null || map != receiverComp.parent.Map)
                return first.DistanceTo(second);
            var delta = ConnectionDelta(first, second, map);
            if (delta.y == 0)
                return first.DistanceTo(second);
            return distributorComp.parent.Faction == receiverComp.parent.Faction
                ? (float)Math.Sqrt(LengthSquared(ref delta)) : float.PositiveInfinity;
        }

        private static bool InRange(ref IntVec3 first, IntVec3 second, float radius, ThingComp distributorComp)
        {
            var delta = ConnectionDelta(first, second, distributorComp.parent.Map);
            return delta.y == 0 ? first.InHorDistOf(second, radius) :
                radius >= 0 && LengthSquared(ref delta) <= radius * radius;
        }

        private static IEnumerable<Thing> FindDistributors(IntVec3 center, Map map, float radius, bool useCenter, ThingComp receiver)
        {
            foreach (var thing in GenRadial.RadialDistinctThingsAround(center, map, radius, useCenter))
                yield return thing;
            if (!ready || !BandCompatibility.TryLocate(map, center, out _, out int sourceBand))
                yield break;

            // Keep the search radius from the original receiver and deduct one cell per floor.
            var seen = new HashSet<Thing>();
            foreach (var projected in BandCompatibility.ShaftCells(map, center))
            {
                if (!BandCompatibility.TryLocate(map, projected, out _, out int band))
                    continue;
                float vertical = band - sourceBand;
                float horizontalSquared = radius * radius - vertical * vertical;
                if (horizontalSquared < 0)
                    continue;
                foreach (var thing in GenRadial.RadialDistinctThingsAround(projected, map, (float)Math.Sqrt(horizontalSquared), true))
                {
                    if (thing is not Building building || building.Faction != receiver.parent.Faction ||
                        !BandCompatibility.TryLocate(map, building.Position, out _, out int candidateBand) || candidateBand != band ||
                        !building.AllComps.Any(comp => distributor.IsInstanceOfType(comp)))
                        continue;
                    var delta = ConnectionDelta(building.Position, center, map);
                    if (LengthSquared(ref delta) <= radius * radius && seen.Add(building))
                        yield return building;
                }
            }
        }
    }
}
