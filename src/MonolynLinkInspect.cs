using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility
{
    [StaticConstructorOnStartup]
    internal static class MonolynLinkInspect
    {
        private const string Owner = MonolynColumns.Owner + ".inspect";
        private static Type receiverType, distributorType;
        private static Func<Map, int> renderBand;
        private static FastInvokeHandler readCandidates, readRegisteredReceivers;
        private static FieldInfo registeredReceiverField;
        private static bool overlayReady;

        static MonolynLinkInspect()
        {
            if (!ModsConfig.IsActive(MonolynColumns.Package) || !ModsConfig.IsActive("astryl.asabovesobelow2"))
                return;
            var harmony = new Harmony(Owner);
            try
            {
                receiverType = AccessTools.TypeByName("ASEL.CompLightReceiver");
                distributorType = receiverType?.Assembly.GetType("ASEL.CompLightDistributor");
                var candidates = receiverType == null ? null : AccessTools.DeclaredField(receiverType, "cachedLightDistributors");
                var registered = distributorType == null ? null : AccessTools.DeclaredField(distributorType, "registeredReceivers");
                var inspect = AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.GetInspectString), Type.EmptyTypes);
                if (!typeof(ThingComp).IsAssignableFrom(receiverType) ||
                    !typeof(IEnumerable).IsAssignableFrom(candidates?.FieldType) ||
                    !typeof(IEnumerable<Thing>).IsAssignableFrom(registered?.FieldType) ||
                    inspect?.ReturnType != typeof(string))
                    throw new InvalidOperationException("Monolyn registered link inspection contract changed.");

                readCandidates = ReadField(candidates);
                readRegisteredReceivers = ReadField(registered);
                registeredReceiverField = registered;
                var hook = AccessTools.DeclaredMethod(typeof(MonolynLinkInspect), nameof(AppendRegisteredLinks));
                harmony.Patch(inspect, postfix: new HarmonyMethod(hook));
                if (!IntegrationStatus.Registered(inspect, Owner, hook))
                    throw new InvalidOperationException("Monolyn link inspection hook was not registered.");
                InstallOverlay();
            }
            catch (Exception error)
            {
                try { harmony.UnpatchAll(Owner); }
                catch (Exception rollback) { IntegrationStatus.NoteFailure("Monolyn link inspection", "rollback", rollback); }
                IntegrationStatus.NoteFailure("Monolyn link inspection", "registered links", error);
            }
        }

        private static FastInvokeHandler ReadField(FieldInfo field)
        {
            var read = typeof(MonolynLinkInspect).GetMethod(nameof(Bind), BindingFlags.Static | BindingFlags.NonPublic)
                .MakeGenericMethod(field.DeclaringType, field.FieldType);
            return (FastInvokeHandler)read.Invoke(null, new object[] { field });
        }

        private static FastInvokeHandler Bind<TOwner, TValue>(FieldInfo field)
            where TOwner : class where TValue : class
        {
            var read = AccessTools.FieldRefAccess<TOwner, TValue>(field);
            return (instance, _) => read((TOwner)instance);
        }

        private static void InstallOverlay()
        {
            var harmony = new Harmony(Owner + ".overlay");
            try
            {
                var view = AccessTools.TypeByName("AsAboveSoBelow.ABBandView");
                var band = view == null ? null : AccessTools.DeclaredMethod(view, "RenderBand", new[] { typeof(Map) });
                var draw = AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.DrawExtraSelectionOverlays),
                    Type.EmptyTypes);
                var native = AccessTools.DeclaredMethod(distributorType, nameof(ThingComp.PostDrawExtraSelectionOverlays), Type.EmptyTypes);
                if (band?.ReturnType != typeof(int) || !band.IsStatic || draw?.ReturnType != typeof(void) ||
                    native?.ReturnType != typeof(void) || Harmony.GetPatchInfo(native)?.Transpilers.Any() == true)
                    throw new InvalidOperationException("Monolyn selection overlay contract changed.");
                renderBand = band.CreateDelegate<Func<Map, int>>();
                var hook = AccessTools.DeclaredMethod(typeof(MonolynLinkInspect), nameof(DrawProjectedLinks));
                harmony.Patch(draw, postfix: new HarmonyMethod(hook));
                var filter = AccessTools.DeclaredMethod(typeof(MonolynLinkInspect), nameof(FilterPhysicalLines));
                harmony.Patch(native, transpiler: new HarmonyMethod(filter));
                if (!IntegrationStatus.Registered(draw, harmony.Id, hook) || !IntegrationStatus.Registered(native, harmony.Id, filter))
                    throw new InvalidOperationException("Monolyn selection overlay hooks were not registered.");
                overlayReady = true;
            }
            catch (Exception error)
            {
                try { harmony.UnpatchAll(harmony.Id); }
                catch (Exception rollback) { IntegrationStatus.NoteFailure("Monolyn link overlay", "rollback", rollback); }
                IntegrationStatus.NoteFailure("Monolyn link overlay", "selection", error);
            }
        }

        private static IEnumerable<CodeInstruction> FilterPhysicalLines(IEnumerable<CodeInstruction> instructions)
        {
            var code = instructions.ToList();
            var mapGetter = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Map));
            int receivers = code.FindIndex(op => op.LoadsField(registeredReceiverField));
            int map = receivers < 1 ? -1 : code.FindIndex(receivers + 1, op => op.Calls(mapGetter));
            int skip = map < 1 ? -1 : code.FindIndex(map + 1,
                op => op.opcode == OpCodes.Br || op.opcode == OpCodes.Br_S);
            if (skip < 0 || skip - map > 12 || skip + 1 >= code.Count || code[skip].operand is not Label next ||
                !code[receivers - 1].opcode.Name.StartsWith("ldloc", StringComparison.Ordinal) ||
                !code[map - 1].opcode.Name.StartsWith("ldloc", StringComparison.Ordinal) ||
                !code[skip + 1].opcode.Name.StartsWith("ldloc", StringComparison.Ordinal))
                throw new InvalidOperationException("Expected native receiver loop with a map rejection branch.");

            var first = code[skip + 1];
            var sourceLoad = new CodeInstruction(code[receivers - 1].opcode, code[receivers - 1].operand);
            sourceLoad.labels.AddRange(first.labels);
            sourceLoad.blocks.AddRange(first.blocks);
            first.labels.Clear();
            first.blocks.Clear();
            code.InsertRange(skip + 1, new[]
            {
                sourceLoad, new CodeInstruction(code[map - 1].opcode, code[map - 1].operand),
                new CodeInstruction(OpCodes.Call, AccessTools.DeclaredMethod(typeof(MonolynLinkInspect), nameof(UsePhysicalLine))),
                new CodeInstruction(OpCodes.Brfalse, next)
            });
            return code;
        }

        private static bool UsePhysicalLine(ThingComp distributor, Thing receiver)
        {
            var source = distributor.parent;
            var map = source.Map;
            if (!overlayReady || map == null || !BandCompatibility.IsBanded(map) ||
                !BandCompatibility.TryLocate(map, source.Position, out _, out int sourceBand) ||
                !BandCompatibility.TryLocate(map, receiver.Position, out _, out int receiverBand))
                return true;
            int view = renderBand(map);
            return sourceBand == view && receiverBand == view;
        }

        private static bool Inspectable(ThingWithComps thing) => thing is Building && thing.Spawned &&
            thing.Map == Find.CurrentMap && thing.Faction == RimWorld.Faction.OfPlayer && BandCompatibility.IsBanded(thing.Map);

        private static IEnumerable<Thing> RegisteredDistributors(ThingWithComps building, ThingComp comp)
        {
            if (readCandidates(comp) is not IEnumerable candidates)
                yield break;
            foreach (var candidate in candidates)
            {
                if (candidate is not ThingComp source || !source.parent.Spawned || source.parent.Map != building.Map ||
                    readRegisteredReceivers(source) is not IEnumerable<Thing> registered)
                    continue;
                foreach (var receiver in registered)
                    if (receiver == building)
                    {
                        yield return source.parent;
                        break;
                    }
            }
        }

        private static void AppendRegisteredLinks(ThingWithComps __instance, ref string __result)
        {
            if (!Inspectable(__instance))
                return;
            foreach (var comp in __instance.AllComps)
                if (receiverType.IsInstanceOfType(comp))
                    foreach (var source in RegisteredDistributors(__instance, comp))
                    {
                        var line = "AASBExt.Monolyn.RegisteredDistributor".Translate(
                            source.LabelCap, BandCompatibility.Level(source.Map, source.Position), source.Position);
                        __result = string.IsNullOrEmpty(__result) ? line : __result + "\n" + line;
                    }
        }

        private static void DrawProjectedLinks(ThingWithComps __instance)
        {
            if (!overlayReady || !Inspectable(__instance))
                return;
            var map = __instance.Map;
            int view = renderBand(map);
            if (!TryProjectVisible(map, __instance.Position, view, out var selected))
                return;
            foreach (var comp in __instance.AllComps)
            {
                if (receiverType.IsInstanceOfType(comp))
                    foreach (var source in RegisteredDistributors(__instance, comp))
                        DrawProjectedLink(map, __instance, selected, source, view);
                else if (distributorType.IsInstanceOfType(comp) &&
                    readRegisteredReceivers(comp) is IEnumerable<Thing> receivers)
                    foreach (var receiver in receivers)
                        DrawProjectedLink(map, __instance, selected, receiver, view);
            }
        }

        private static void DrawProjectedLink(Map map, Thing selectedThing, IntVec3 selected, Thing endpoint, int view)
        {
            if (endpoint?.Spawned != true || endpoint.Map != map ||
                !TryProjectVisible(map, endpoint.Position, view, out var other) ||
                selected == selectedThing.Position && other == endpoint.Position || selected == other)
                return;
            const AltitudeLayer layer = AltitudeLayer.MetaOverlays;
            GenDraw.DrawLineBetween(selected.ToVector3ShiftedWithAltitude(layer), other.ToVector3ShiftedWithAltitude(layer));
        }

        private static bool TryProjectVisible(Map map, IntVec3 start, int view, out IntVec3 projected)
        {
            projected = start;
            if (!BandCompatibility.TryLocate(map, start, out _, out int band) || band > view ||
                map.fogGrid.IsFogged(start))
                return false;
            while (band < view)
            {
                if (!BandCompatibility.TryAdjacent(map, projected, true, out var upper) ||
                    !BandCompatibility.TryLocate(map, upper, out _, out int next) || next != band + 1 ||
                    map.fogGrid.IsFogged(upper))
                    return false;
                bool glass = BandCompatibility.TryGlass(map, upper, out var lower, out _) && lower == projected;
                bool open = map.terrainGrid.TerrainAt(upper)?.defName == "AB_OpenAir" &&
                    map.roofGrid.RoofAt(projected) == null && map.edificeGrid[projected]?.def.blockLight != true;
                if (!glass && !open)
                    return false;
                projected = upper;
                band = next;
            }
            return true;
        }
    }
}
