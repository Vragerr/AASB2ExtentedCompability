using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AASB2ExtendedCompatibility
{
    [StaticConstructorOnStartup]
    internal static class MagicStorageRisers
    {
        internal const string Package = "mjcg.magicstorage";
        internal const string Owner = CompatibilityStatus.HarmonyId + ".magic-storage-risers";
        private static readonly ConditionalWeakTable<Map, StorageRiserIndex> Links = new();
        private static Type hostType, nodeType;
        private static ThingDef carrierDef, regularConduit, hiddenConduit;
        private static ResearchProjectDef requiredResearch;
        private static MethodInfo collect, enqueue, collectLinked, enqueueLinked, logicalRebuild;
        private static Func<MapComponent, Action> dirty;
        private static Func<Building, IntVec3?> upperCell;
        internal static bool Ready { get; }

        static MagicStorageRisers()
        {
            if (!ModsConfig.IsActive(Package) || !ModsConfig.IsActive("astryl.asabovesobelow2"))
                return;
            var harmony = new Harmony(Owner);
            try
            {
                hostType = AccessTools.TypeByName("MagicStorage.MapComponent_StorageNetworks");
                var node = hostType?.Assembly.GetType("MagicStorage.CompStorageNode");
                var network = hostType?.Assembly.GetType("MagicStorage.StorageNetwork");
                var column = AccessTools.TypeByName("AsAboveSoBelow.Building_ABColumn");
                var conduit = DefDatabase<ThingDef>.GetNamedSilentFail("MS_StorageConduit");
                regularConduit = conduit;
                hiddenConduit = DefDatabase<ThingDef>.GetNamedSilentFail("MS_HiddenStorageConduit");
                carrierDef = DefDatabase<ThingDef>.GetNamedSilentFail(CarrierName);
                nodeType = node;
                requiredResearch = DefDatabase<ResearchProjectDef>.GetNamedSilentFail("MS_BasicMagicStorage");
                if (!typeof(MapComponent).IsAssignableFrom(hostType) || !typeof(ThingComp).IsAssignableFrom(node) ||
                    network == null || !typeof(Building).IsAssignableFrom(column) || requiredResearch == null ||
                    conduit?.comps?.Any(comp => comp.compClass == node) != true ||
                    carrierDef?.comps?.Any(comp => comp.compClass == node) != true ||
                    carrierDef.thingClass != conduit.thingClass || carrierDef.designationCategory != null ||
                    conduit.researchPrerequisites?.Contains(requiredResearch) != true ||
                    !HasColumnComp("AB_ColumnData", column) && !HasColumnComp("AB_WallRiserData", column))
                    throw new InvalidOperationException("Storage conduit, research or column definitions changed.");

                collect = Require(hostType, "CollectAdjacent", typeof(void), typeof(IntVec3), node, typeof(HashSet<>).MakeGenericType(network));
                enqueue = Require(hostType, "EnqueueAt", typeof(void), typeof(IntVec3), node,
                    typeof(HashSet<>).MakeGenericType(node), typeof(Queue<>).MakeGenericType(node));
                var incremental = Require(hostType, "ConnectIncrementally", typeof(void), node, typeof(List<IntVec3>));
                var rebuild = Require(hostType, "Rebuild", typeof(void));
                var unregister = Require(hostType, "Unregister", typeof(void), node);
                var markDirty = Require(hostType, "MarkDirty", typeof(void));
                var up = Require(column, "TryUpCell", typeof(bool), typeof(IntVec3).MakeByRefType());
                var ensure = Require(column, "EnsureCarriers", typeof(void));
                var faction = Require(typeof(Building), nameof(Building.SetFaction), typeof(void), typeof(Faction), typeof(Pawn));
                var finalize = Require(hostType, nameof(MapComponent.FinalizeInit), typeof(void));
                var logical = hostType.Assembly.GetType("MagicStorage.LogicalFloorsStoragePatches");
                logicalRebuild = logical == null ? null : AccessTools.DeclaredMethod(logical, "RebuildCalls");
                var connected = logical == null ? null : AccessTools.DeclaredMethod(logical, "Connected", new[] { node, node });
                if (logical != null && (connected?.IsStatic != true || connected.ReturnType != typeof(bool)))
                    throw new InvalidOperationException("Magic Storage logical-floor rule changed.");

                var bridge = typeof(StorageHooks<,,>).MakeGenericType(hostType, node, network);
                AccessTools.DeclaredMethod(bridge, "Bind").Invoke(null, new object[] { collect, enqueue });
                collectLinked = AccessTools.DeclaredMethod(bridge, "Collect");
                enqueueLinked = AccessTools.DeclaredMethod(bridge, "Enqueue");
                dirty = component => markDirty.CreateDelegate<Action>(component);
                var binding = AccessTools.DeclaredMethod(typeof(MagicStorageRisers), nameof(BindUpperCell)).MakeGenericMethod(column);
                upperCell = (Func<Building, IntVec3?>)binding.Invoke(null, new object[] { up });

                Patch(harmony, incremental, nameof(CollectOccupiedCell), true);
                Patch(harmony, rebuild, nameof(EnqueueOccupiedCell), true);
                var restore = AccessTools.DeclaredMethod(typeof(MagicStorageRisers), nameof(RestoreDirtyEndpoints));
                harmony.Patch(rebuild, prefix: new HarmonyMethod(restore));
                if (!IntegrationStatus.Registered(rebuild, Owner, restore))
                    throw new InvalidOperationException("Storage endpoint recovery hook was not registered.");
                Patch(harmony, unregister, nameof(QueueRemovedEndpoints), false);
                Patch(harmony, ensure, nameof(RefreshColumn), false);
                Patch(harmony, faction, nameof(RefreshColumn), false);
                Patch(harmony, finalize, nameof(RefreshAfterLoad), false);
                if (connected != null)
                    Patch(harmony, connected, nameof(ConnectColumnEndpoints), false);
                Ready = true;
            }
            catch (Exception error)
            {
                try { harmony.UnpatchAll(Owner); }
                catch (Exception rollback) { IntegrationStatus.NoteFailure("Magic Storage risers", "rollback", rollback); }
                IntegrationStatus.NoteFailure("Magic Storage risers", "network topology", error);
                Log.Warning("[AASB2 Extended] Magic Storage column integration unavailable: " + error.GetBaseException().Message);
            }
        }

        private static bool HasColumnComp(string defName, Type column)
        {
            var def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
            return def != null && column.IsAssignableFrom(def.thingClass) &&
                def.comps?.Any(comp => comp.compClass == typeof(CompMagicStorageRiser)) == true;
        }

        private static MethodInfo Require(Type type, string method, Type returns, params Type[] args)
        {
            var resolved = AccessTools.DeclaredMethod(type, method, args);
            if (resolved?.ReturnType != returns || resolved.IsStatic)
                throw new MissingMethodException(type.FullName, method);
            return resolved;
        }

        private static void Patch(Harmony harmony, MethodInfo target, string name, bool transpiler)
        {
            var hook = AccessTools.DeclaredMethod(typeof(MagicStorageRisers), name);
            if (transpiler && Harmony.GetPatchInfo(target)?.Transpilers.Any(patch => patch.owner != Owner &&
                (name != nameof(EnqueueOccupiedCell) || patch.PatchMethod != logicalRebuild)) == true)
                throw new InvalidOperationException("Another transpiler changes " + target.Name);
            if (!IntegrationStatus.Registered(target, Owner, hook))
                harmony.Patch(target, postfix: transpiler ? null : new HarmonyMethod(hook),
                    transpiler: transpiler ? new HarmonyMethod(hook) { priority = Priority.Last } : null);
            if (!IntegrationStatus.Registered(target, Owner, hook))
                throw new InvalidOperationException("Patch registration failed: " + target.Name);
        }

        private delegate bool UpCell<T>(T column, out IntVec3 upper) where T : Building;
        private static Func<Building, IntVec3?> BindUpperCell<T>(MethodInfo method) where T : Building
        {
            var up = method.CreateDelegate<UpCell<T>>();
            return column => column is T typed && up(typed, out var cell) ? cell : null;
        }

        private static IEnumerable<CodeInstruction> CollectOccupiedCell(IEnumerable<CodeInstruction> instructions) =>
            ReplaceOccupiedCall(instructions, collect, collectLinked);

        private static IEnumerable<CodeInstruction> EnqueueOccupiedCell(IEnumerable<CodeInstruction> instructions) =>
            ReplaceOccupiedCall(instructions, enqueue, enqueueLinked);

        internal static IEnumerable<CodeInstruction> ReplaceOccupiedCall(IEnumerable<CodeInstruction> instructions,
            MethodInfo original, MethodInfo replacement)
        {
            var body = instructions.ToList();
            var sites = body.Select((op, index) => (op, index)).Where(site => site.op.Calls(original)).ToArray();
            if (sites.Length != 2 || !body.Skip(sites[0].index + 1).Take(sites[1].index - sites[0].index - 1)
                .Any(op => op.operand is FieldInfo field && field.DeclaringType == typeof(GenAdj) &&
                    field.Name == nameof(GenAdj.CardinalDirections)))
                throw new InvalidOperationException("Expected occupied-cell lookup followed by cardinal neighbours.");
            sites[0].op.opcode = OpCodes.Call;
            sites[0].op.operand = replacement;
            return body;
        }

        private static void RefreshColumn(Building __instance)
        {
            if (__instance is ThingWithComps building)
                building.GetComp<CompMagicStorageRiser>()?.Refresh();
        }

        private static void RefreshAfterLoad(MapComponent __instance, Map ___map)
        {
            if (!Ready || ___map == null)
                return;
            // Native load may rebuild while the last columns are still spawning.
            foreach (var name in new[] { "AB_ColumnData", "AB_WallRiserData" })
            {
                var def = DefDatabase<ThingDef>.GetNamedSilentFail(name);
                if (def != null)
                    foreach (var thing in ___map.listerThings.ThingsOfDef(def))
                        if (thing is Building column)
                            RefreshColumn(column);
            }
            foreach (var carrier in ___map.listerThings.ThingsOfDef(carrierDef).ToArray())
                RemoveUnusedCarrier(___map, carrier.Position, carrier.Faction);
            if (Links.TryGetValue(___map, out var links) && links.Count > 0)
                MarkDirty(___map);
        }

        private static void QueueRemovedEndpoints(Map ___map, ThingComp __0)
        {
            if (!Ready || ___map == null || !Links.TryGetValue(___map, out var links))
                return;
            foreach (var cell in __0.parent.OccupiedRect())
                if (links.TryGet(cell, out var edges) && edges.Exists(edge => edge.Faction == __0.parent.Faction))
                    links.PendingEndpoints.Add((cell, __0.parent.Faction));
        }

        private static void RestoreDirtyEndpoints(Map ___map)
        {
            if (!Ready || ___map == null || !Links.TryGetValue(___map, out var links) ||
                links.PendingEndpoints.Count == 0)
                return;
            foreach (var (cell, faction) in links.PendingEndpoints)
                if (links.TryGet(cell, out var edges) && edges.Exists(edge => edge.Faction == faction))
                    EnsureEndpoint(___map, cell, faction);
            links.PendingEndpoints.Clear();
        }

        private static void ConnectColumnEndpoints(ThingComp __0, ThingComp __1, ref bool __result)
        {
            if (__result || !Ready)
                return;
            var first = __0.parent;
            var second = __1.parent;
            var map = first.Map;
            if (map == null || second.Map != map || first.Faction != second.Faction ||
                !Links.TryGetValue(map, out var links))
                return;
            var secondRect = second.OccupiedRect();
            foreach (var cell in first.OccupiedRect())
                if (links.TryGet(cell, out var edges) &&
                    edges.Exists(edge => edge.Faction == first.Faction && secondRect.Contains(edge.Other(cell))))
                {
                    __result = true;
                    return;
                }
        }

        internal static IntVec3? Upper(Building column) => Ready && column.Spawned ? upperCell(column) : null;
        internal static bool Researched => requiredResearch?.IsFinished == true;
        internal static StorageRiserIndex Index(Map map) => Links.GetOrCreateValue(map);

        internal static bool EnsureEndpoint(Map map, IntVec3 cell, Faction faction)
        {
            if (!cell.InBounds(map))
                return false;
            foreach (var thing in cell.GetThingList(map))
                if (thing is ThingWithComps building && thing.Spawned && thing.Faction == faction &&
                    building.AllComps.Any(comp => nodeType.IsInstanceOfType(comp)))
                    return true;
            foreach (var thing in cell.GetThingList(map))
                if (IsConduit(thing.def.entityDefToBuild as ThingDef ?? thing.def) ||
                    GenSpawn.SpawningWipes(carrierDef, thing.def))
                    return false;

            var carrier = (Building)ThingMaker.MakeThing(carrierDef);
            carrier.SetFaction(faction);
            return GenSpawn.Spawn(carrier, cell, map).Spawned;
        }

        internal const string CarrierName = "AASBExt_MagicStorageRiserCarrier";
        internal static bool IsOwnedCarrier(ThingDef def) => def?.defName == CarrierName;

        internal static bool IsConduit(ThingDef def) =>
            def != null && (def == regularConduit || def == hiddenConduit || def == carrierDef);

        internal static bool ReservesEndpoint(Map map, IntVec3 cell) =>
            Ready && map != null && Links.TryGetValue(map, out var links) && links.TryGet(cell, out _);

        internal static void RemoveUnusedCarrier(Map map, IntVec3 cell, Faction faction)
        {
            if (Index(map).TryGet(cell, out var edges) && edges.Exists(edge => edge.Faction == faction))
                return;
            foreach (var thing in cell.GetThingList(map))
            {
                if (thing.def != carrierDef || thing.Faction != faction)
                    continue;
                thing.Destroy(DestroyMode.Vanish);
                return;
            }
        }

        private static readonly ConditionalWeakTable<MapComponent, Action> Invalidators = new();
        internal static void MarkDirty(Map map)
        {
            if (map.GetComponent(hostType) is MapComponent host)
                Invalidators.GetValue(host, component => dirty(component))();
        }

        private static class StorageHooks<THost, TNode, TNetwork>
            where THost : MapComponent where TNode : ThingComp
        {
            private static Action<THost, IntVec3, TNode, HashSet<TNetwork>> originalCollect;
            private static Action<THost, IntVec3, TNode, HashSet<TNode>, Queue<TNode>> originalEnqueue;

            internal static void Bind(MethodInfo collectMethod, MethodInfo enqueueMethod)
            {
                originalCollect = collectMethod.CreateDelegate<Action<THost, IntVec3, TNode, HashSet<TNetwork>>>();
                originalEnqueue = enqueueMethod.CreateDelegate<Action<THost, IntVec3, TNode, HashSet<TNode>, Queue<TNode>>>();
            }

            internal static void Collect(THost host, IntVec3 cell, TNode root, HashSet<TNetwork> result)
            {
                originalCollect(host, cell, root, result);
                if (Ready && root.parent.Map is Map map && Links.TryGetValue(map, out var links) &&
                    links.TryGet(cell, out var edges))
                    foreach (var edge in edges)
                        if (edge.Faction == root.parent.Faction)
                            originalCollect(host, edge.Other(cell), root, result);
            }

            internal static void Enqueue(THost host, IntVec3 cell, TNode root, HashSet<TNode> visited, Queue<TNode> queue)
            {
                originalEnqueue(host, cell, root, visited, queue);
                if (Ready && root.parent.Map is Map map && Links.TryGetValue(map, out var links) &&
                    links.TryGet(cell, out var edges))
                    foreach (var edge in edges)
                        if (edge.Faction == root.parent.Faction)
                            originalEnqueue(host, edge.Other(cell), root, visited, queue);
            }
        }
    }

    internal sealed class StorageRiserIndex
    {
        internal readonly record struct Edge(IntVec3 Lower, IntVec3 Upper, Faction Faction)
        {
            internal IntVec3 Other(IntVec3 cell) => cell == Lower ? Upper : Lower;
        }

        private readonly Dictionary<IntVec3, List<Edge>> edges = new();
        internal readonly HashSet<(IntVec3 Cell, Faction Faction)> PendingEndpoints = new();
        internal int Count => edges.Count;
        internal bool TryGet(IntVec3 cell, out List<Edge> result) => edges.TryGetValue(cell, out result);

        internal void Add(Edge edge)
        {
            AddAt(edge.Lower, edge);
            AddAt(edge.Upper, edge);
        }

        internal void Remove(Edge edge)
        {
            RemoveAt(edge.Lower, edge);
            RemoveAt(edge.Upper, edge);
        }

        private void AddAt(IntVec3 cell, Edge edge)
        {
            if (!edges.TryGetValue(cell, out var list))
                edges[cell] = list = new List<Edge>(2);
            list.Add(edge);
        }

        private void RemoveAt(IntVec3 cell, Edge edge)
        {
            if (edges.TryGetValue(cell, out var list) && list.Remove(edge) && list.Count == 0)
                edges.Remove(cell);
        }
    }

    public sealed class CompMagicStorageRiser : ThingComp
    {
        private bool enabled;
        private Map indexedMap;
        private StorageRiserIndex.Edge edge;

        internal bool LinkEnabled => enabled;

        internal bool CanClearInactiveLink => enabled && indexedMap == null &&
            parent is Building { Spawned: true } && parent.Faction == Faction.OfPlayer &&
            parent.def?.defName is "AB_ColumnData" or "AB_WallRiserData" &&
            Scribe.mode == LoadSaveMode.Inactive;

        internal void ClearInactiveLink()
        {
            if (CanClearInactiveLink)
                enabled = false;
        }

        public override void PostExposeData() => Scribe_Values.Look(ref enabled, "aasbExtMagicStorageLink", false);
        public override void PostSpawnSetup(bool respawningAfterLoad)
        {
            if (!respawningAfterLoad)
                Refresh();
        }
        public override void PostDeSpawn(Map map, DestroyMode mode = DestroyMode.Vanish) => RemoveLink();

        internal void Refresh()
        {
            if (Scribe.mode != LoadSaveMode.Inactive)
                return;
            if (!MagicStorageRisers.Ready || !enabled || parent.Faction != Faction.OfPlayer || parent is not Building column ||
                MagicStorageRisers.Upper(column) is not IntVec3 upper || upper == parent.Position)
            {
                RemoveLink();
                return;
            }

            var map = parent.Map;
            var next = new StorageRiserIndex.Edge(parent.Position, upper, parent.Faction);
            var index = MagicStorageRisers.Index(map);
            if (indexedMap == map && edge == next)
            {
                if (MagicStorageRisers.EnsureEndpoint(map, next.Lower, next.Faction) &&
                    MagicStorageRisers.EnsureEndpoint(map, next.Upper, next.Faction))
                    return;
                RemoveLink();
                return;
            }
            RemoveLink();
            if (!MagicStorageRisers.EnsureEndpoint(map, next.Lower, next.Faction) ||
                !MagicStorageRisers.EnsureEndpoint(map, next.Upper, next.Faction))
            {
                MagicStorageRisers.RemoveUnusedCarrier(map, next.Lower, next.Faction);
                MagicStorageRisers.RemoveUnusedCarrier(map, next.Upper, next.Faction);
                return;
            }
            indexedMap = map;
            edge = next;
            index.Add(edge);
            MagicStorageRisers.MarkDirty(map);
        }

        private void RemoveLink()
        {
            if (indexedMap == null)
                return;
            var map = indexedMap;
            indexedMap = null;
            MagicStorageRisers.Index(map).Remove(edge);
            MagicStorageRisers.RemoveUnusedCarrier(map, edge.Lower, edge.Faction);
            MagicStorageRisers.RemoveUnusedCarrier(map, edge.Upper, edge.Faction);
            MagicStorageRisers.MarkDirty(map);
        }

        public override IEnumerable<Gizmo> CompGetGizmosExtra()
        {
            if (!MagicStorageRisers.Ready || parent is not Building column || parent.Faction != Faction.OfPlayer)
                yield break;
            var toggle = new Command_Toggle
            {
                icon = parent.def.uiIcon,
                defaultLabel = "AASBExt.MagicStorage.Link".Translate(),
                defaultDesc = "AASBExt.MagicStorage.LinkDescription".Translate(),
                isActive = () => indexedMap != null,
                toggleAction = () =>
                {
                    if (!enabled && (!MagicStorageRisers.Researched || MagicStorageRisers.Upper(column) == null))
                        return;
                    enabled = indexedMap == null;
                    Refresh();
                    if (enabled && indexedMap == null)
                    {
                        enabled = false;
                        Messages.Message("AASBExt.MagicStorage.EndpointBlocked".Translate(),
                            parent, MessageTypeDefOf.RejectInput, false);
                    }
                }
            };
            if (!enabled && !MagicStorageRisers.Researched)
                toggle.Disable("AASBExt.MagicStorage.NeedsResearch".Translate());
            else if (!enabled && MagicStorageRisers.Upper(column) == null)
                toggle.Disable("AASBExt.MagicStorage.NoUpperCell".Translate());
            yield return toggle;
        }
    }
}
