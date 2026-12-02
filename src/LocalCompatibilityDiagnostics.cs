using System;
using System.Text;
using System.Collections.Generic;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace AASB2ExtendedCompatibility
{
    internal static class LocalCompatibilityDiagnostics
    {
        [DebugAction("AASB2 Extended", "Inspect projected object", actionType = DebugActionType.ToolMap,
            allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void InspectObject()
        {
            var map = Find.CurrentMap;
            var cell = UI.MouseCell();
            if (map == null || !cell.InBounds(map))
                return;
            var output = new StringBuilder("[AASB2 Extended] Object graphics at ").Append(cell);
            output.Append(" glass rendering=").Append(CompatibilityStatus.FloorSettings?.EnableVisual);
            AppendGraphicsCell(output, map, cell);
            if (BandCompatibility.TryAdjacent(map, cell, false, out var lower) && lower.InBounds(map))
            {
                output.AppendLine().Append("Lower native cell:");
                AppendGraphicsCell(output, map, lower);
            }
            foreach (var neighbor in GenAdj.CardinalDirections)
            {
                var adjacent = cell + neighbor;
                if (adjacent.InBounds(map) && BandCompatibility.SameFloor(map, cell, adjacent))
                    AppendGraphicsCell(output, map, adjacent);
            }
            foreach (var thing in cell.GetThingList(map))
            {
                var type = thing.GetType();
                output.AppendLine().Append(thing.def.defName).Append(" class=").Append(type.FullName)
                    .Append(" drawer=").Append(thing.def.drawerType).Append(" graphic=").Append(thing.Graphic?.GetType().Name)
                    .Append(" DrawAt=").Append(AccessTools.Method(type, "DrawAt",
                        new[] { typeof(UnityEngine.Vector3), typeof(bool) })?.DeclaringType?.FullName)
                    .Append(" Print=").Append(AccessTools.Method(type, nameof(Thing.Print),
                        new[] { typeof(SectionLayer) })?.DeclaringType?.FullName);
                if (thing is ThingWithComps holder)
                    foreach (var component in holder.AllComps)
                        output.Append(" ").Append(component.GetType().FullName);
            }
            DiagnosticReports.Write("projected-object", output.ToString());
        }

        private static void AppendGraphicsCell(StringBuilder output, Map map, IntVec3 cell)
        {
            var terrain = map.terrainGrid;
            var edifice = cell.GetEdifice(map);
            var section = map.mapDrawer.SectionAt(cell);
            var nativeType = AccessTools.TypeByName("AsAboveSoBelow.SectionLayer_ABBelowV2");
            output.AppendLine().Append(cell).Append(" floor=").Append(BandCompatibility.Level(map, cell))
                .Append(" terrain=").Append(terrain.TerrainAt(cell)?.defName).Append(" base=").Append(terrain.BaseTerrainAt(cell)?.defName)
                .Append(" roof=").Append(map.roofGrid.RoofAt(cell)?.defName)
                .Append(" edifice=").Append(edifice?.def.defName).Append(" natural rock=").Append(edifice?.def.building?.isNaturalRock)
                .Append(" physical fill=").Append(edifice?.def.Fillage)
                .Append(" link flags=").Append(edifice?.def.graphicData?.linkFlags)
                .Append(" AASB2 below layer=").Append(nativeType != null && section?.GetLayer(nativeType) != null)
                .Append(" glass layer=").Append(section?.GetLayer(typeof(SectionLayer_GlassView)) != null)
                .Append(" glass cell=").Append(BandCompatibility.TryGlass(map, cell, out _, out var reason))
                .Append(" (").Append(reason).Append(')');
        }

        internal static void SavePawnExit(Pawn pawn)
        {
            var map = pawn.Map;
            var job = pawn.CurJob;
            var lord = pawn.GetLord();
            var target = job?.targetA ?? LocalTargetInfo.Invalid;
            var output = new StringBuilder("[AASB2 Extended] Selected pawn navigation")
                .AppendLine().Append("pawn=").Append(pawn.ThingID).Append(" cell=").Append(pawn.Position)
                .Append(" floor=").Append(BandCompatibility.Level(map, pawn.Position))
                .Append(" job=").Append(job?.def?.defName).Append(" driver=").Append(pawn.jobs?.curDriver?.GetType().Name)
                .Append(" lord=").Append(lord?.LordJob?.GetType().Name)
                .Append(" toil=").Append(lord?.CurLordToil?.GetType().Name)
                .Append(" carried=").Append(pawn.carryTracker?.CarriedThing?.def?.defName)
                .AppendLine().Append("target A=").Append(target).Append(" B=").Append(job?.targetB)
                .Append(" C=").Append(job?.targetC);
            if (target.IsValid && target.Cell.InBounds(map))
                output.Append(" floor=").Append(BandCompatibility.Level(map, target.Cell))
                    .Append(" standable=").Append(target.Cell.Standable(map))
                    .Append(" onCellReachable=").Append(pawn.CanReach(target, PathEndMode.OnCell, Danger.Deadly))
                    .Append(" touchReachable=").Append(pawn.CanReach(target, PathEndMode.Touch, Danger.Deadly));
            var destination = pawn.pather?.Destination ?? LocalTargetInfo.Invalid;
            output.AppendLine().Append("path destination=").Append(destination)
                .Append(" moving=").Append(pawn.pather?.Moving);
            if (pawn.pather?.Moving == true && destination.IsValid && destination.Cell.InBounds(map))
                AppendNativeTransitions(output, pawn, destination);
            else if (target.IsValid && target.Cell.InBounds(map))
                AppendNativeTransitions(output, pawn, target);
            output.AppendLine().Append("can reach native map edge=")
                .Append(map.reachability.CanReachMapEdge(pawn.Position, TraverseParms.For(pawn, pawn.NormalMaxDanger())));
            if (BandCompatibility.TrySurface(map, out var surface))
                output.AppendLine().Append("logical surface=").Append(surface).Append(" physical size=").Append(map.Size);
            DiagnosticReports.Write("pawn-exit", output.ToString());
        }

        private static void AppendNativeTransitions(StringBuilder output, Pawn pawn, LocalTargetInfo goal)
        {
            var map = pawn.Map;
            var cell = pawn.Position;
            if (BandCompatibility.SameFloor(map, cell, goal.Cell))
                return;
            var type = AccessTools.TypeByName("AsAboveSoBelow.ABWormhole");
            var byRefDoor = typeof(Building_Door).MakeByRefType();
            var select = type == null ? null : AccessTools.DeclaredMethod(type, "TryGetTransit",
                new[] { typeof(Map), typeof(IntVec3), typeof(IntVec3), typeof(Pawn), byRefDoor, byRefDoor,
                    typeof(LocalTargetInfo) });
            if (select?.ReturnType != typeof(bool) || !select.IsStatic)
            {
                output.AppendLine().Append("native transit contract unavailable");
                return;
            }

            var visited = new HashSet<IntVec3>();
            try
            {
                while (!BandCompatibility.SameFloor(map, cell, goal.Cell))
                {
                    if (!visited.Add(cell))
                    {
                        output.AppendLine().Append("native transit cycle at ").Append(cell);
                        return;
                    }
                    object[] args = { map, cell, goal.Cell, pawn, null, null, goal };
                    if (!(bool)select.Invoke(null, args) || args[4] is not Building_Door entry ||
                        args[5] is not Building_Door exit || !entry.Spawned || !exit.Spawned)
                    {
                        output.AppendLine().Append("no native transit selected from ").Append(cell);
                        return;
                    }
                    output.AppendLine().Append("native transit ").Append(entry.Position)
                        .Append(" [").Append(entry.def.defName).Append("] -> ").Append(exit.Position)
                        .Append(" [").Append(exit.def.defName).Append(']');
                    cell = exit.Position;
                }
            }
            catch (Exception error)
            {
                output.AppendLine().Append("native transit query failed: ").Append(error.GetBaseException().Message);
            }
        }

        [DebugAction("AASB2 Extended", "Inspect logical surface", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        internal static void InspectSurface()
        {
            var map = Find.CurrentMap;
            if (!BandCompatibility.TrySurface(map, out var surface))
                return;
            var output = new StringBuilder("[AASB2 Extended] Logical surface")
                .Append(" seed=").Append(Find.World.info.seedString).Append(" tile=").Append(map.Tile)
                .Append(" physical=").Append(map.Size).Append(" rect=").Append(surface);
            if (map.Tile.Valid && map.Tile.Tile?.Mutators != null)
                foreach (var mutator in map.Tile.Tile.Mutators)
                    output.Append(" mutator=").Append(mutator.defName);
            AppendEdge(output, map, "north", surface.minX, surface.maxZ, surface.Width, 1, 0);
            AppendEdge(output, map, "south", surface.minX, surface.minZ, surface.Width, 1, 0);
            AppendEdge(output, map, "west", surface.minX, surface.minZ, surface.Height, 0, 1);
            AppendEdge(output, map, "east", surface.maxX, surface.minZ, surface.Height, 0, 1);
            DiagnosticReports.Write("geology", output.ToString());
        }

        private static void AppendEdge(StringBuilder output, Map map, string name, int x, int z, int length, int dx, int dz)
        {
            int standable = 0, physicalEdge = 0, physicalStandable = 0;
            for (int step = 0; step < length; step++)
            {
                var cell = new IntVec3(x + dx * step, 0, z + dz * step);
                bool walkable = cell.Standable(map);
                bool atPhysicalEdge = cell.x == 0 || cell.z == 0 ||
                    cell.x == map.Size.x - 1 || cell.z == map.Size.z - 1;
                if (walkable)
                    standable++;
                if (atPhysicalEdge)
                {
                    physicalEdge++;
                    if (walkable)
                        physicalStandable++;
                }
            }
            output.AppendLine().Append(name).Append(" logical standable=").Append(standable).Append('/').Append(length)
                .Append(" physical-edge overlap=").Append(physicalEdge)
                .Append(" standable on both=").Append(physicalStandable);
            for (int i = 0; i < 9; i++)
            {
                int step = i * (length - 1) / 8;
                var cell = new IntVec3(x + dx * step, 0, z + dz * step);
                output.Append(" ").Append(map.terrainGrid.TerrainAt(cell)?.defName);
                var rock = cell.GetEdifice(map);
                var roof = map.roofGrid.RoofAt(cell);
                if (roof != null)
                    output.Append("/roof=").Append(roof.defName);
                if (rock?.def.building?.isNaturalRock == true)
                    output.Append("/rock=").Append(rock.def.defName);
            }
        }

        [DebugAction("AASB2 Extended", "Inspect Skiptech door cell", actionType = DebugActionType.ToolMap,
            allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void InspectSkiptechCell()
        {
            SaveSkipdoor(Find.CurrentMap, UI.MouseCell());
        }

        internal static void SaveSkipdoor(Map map, IntVec3 cell)
        {
            if (!ModsConfig.IsActive("migcorp.skiptech") || !BandCompatibility.TryLocate(map, cell, out var local, out int band))
                return;
            var output = new StringBuilder("[AASB2 Extended] Skiptech cell ").Append(cell)
                .Append(" local=").Append(local).Append(" band=").Append(band);
            var region = map.regionGrid.GetRegionAt_NoRebuild_InvalidAllowed(cell);
            output.Append(" region=").Append(region?.id).Append(" valid=").Append(region?.valid)
                .Append(" door=").Append(region?.IsDoorway);
            foreach (var thing in cell.GetThingList(map))
                if (thing is ThingWithComps holder)
                    foreach (var comp in holder.AllComps)
                        if (comp.GetType().FullName == "MigCorp.Skiptech.SkipNet.Comps.CompSkipdoor")
                            output.Append(" skipdoor=").Append(thing.ThingID)
                                .Append(" assembly=").Append(comp.GetType().Assembly.GetName().Version);
            DiagnosticReports.Write("skipdoor", output.ToString());
        }
    }
}
