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

        [DebugAction("AASB2 Extended", "Inspect stair weather shading", actionType = DebugActionType.ToolMap,
            allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void InspectStairWeather()
        {
            var map = Find.CurrentMap;
            var cell = UI.MouseCell();
            if (map == null || !cell.InBounds(map))
                return;

            var report = new StringBuilder("Stair weather shading at ").Append(cell)
                .Append(" weather=").Append(map.weatherManager.curWeather?.defName)
                .Append(" frame=").Append(UnityEngine.Time.frameCount)
                .Append(" stair indoor mask active=").Append(StairWeatherMask.Ready);
            AppendWeatherLayers(report, "current", map.weatherManager.curWeather);
            if (AccessTools.Field(typeof(WeatherManager), "lastWeather")?.GetValue(map.weatherManager) is WeatherDef previous)
                AppendWeatherLayers(report, "previous", previous);
            object cloudMesh = null;
            var sky = ModsConfig.IsActive("choco.quietwonders") ? AccessTools.TypeByName("QuietWonders.QWSky") : null;
            var cloudField = sky == null ? null : AccessTools.DeclaredField(sky, "cloudMesh");
            if (cloudField?.FieldType.FullName == "QuietWonders.QWCellMesh" && cloudField.IsStatic)
                cloudMesh = cloudField.GetValue(null);
            var meshType = cloudMesh?.GetType();
            var meshCells = meshType == null ? null :
                AccessTools.Field(meshType, "Cells")?.GetValue(cloudMesh) as ICollection<IntVec3>;
            var meshMap = meshType == null ? null : AccessTools.Field(meshType, "builtMap")?.GetValue(cloudMesh);
            var meshFrame = meshType == null ? null : AccessTools.Field(meshType, "builtFrame")?.GetValue(cloudMesh);
            report.AppendLine().Append("Quiet Wonders cloud mesh map=").Append(meshMap ?? "unavailable")
                .Append(" last rebuild frame=").Append(meshFrame ?? "unavailable");
            if (sky != null && AccessTools.Field(sky, "CloudMat")?.GetValue(null) is UnityEngine.Material cloudMaterial)
                report.Append(" shader=").Append(cloudMaterial.shader?.name).Append(" queue=").Append(cloudMaterial.renderQueue);

            var checkedCells = new HashSet<IntVec3>();
            var stairs = new HashSet<Thing>();
            InspectBand(cell);
            if (BandCompatibility.TryAdjacent(map, cell, true, out var upper))
                InspectBand(upper);
            if (BandCompatibility.TryAdjacent(map, cell, false, out var lower))
                InspectBand(lower);
            foreach (var stair in stairs)
            {
                var material = stair.Graphic?.MatAt(stair.Rotation, stair);
                report.AppendLine().Append(stair.def.defName).Append(" position=").Append(stair.Position)
                    .Append(" rotation=").Append(stair.Rotation).Append(" drawPos=").Append(stair.DrawPos)
                    .Append(" size=").Append(stair.def.size).Append(" graphic size=").Append(stair.Graphic?.drawSize)
                    .Append(" layer=").Append(stair.def.altitudeLayer).Append(" drawer=").Append(stair.def.drawerType)
                    .Append(" shader=").Append(material?.shader?.name).Append(" queue=").Append(material?.renderQueue);
                var rect = stair.OccupiedRect().ExpandedBy(1).ClipInsideMap(map);
                foreach (var part in rect.Cells)
                    if (BandCompatibility.SameFloor(map, stair.Position, part))
                        InspectCell(part);
            }
            DiagnosticReports.Write("stair-weather", report.ToString());

            void InspectBand(IntVec3 where)
            {
                InspectCell(where);
                if (where.InBounds(map))
                    foreach (var thing in where.GetThingList(map))
                        if (thing.GetType().FullName == "AsAboveSoBelow.Building_ABStairs2")
                            stairs.Add(thing);
            }

            void InspectCell(IntVec3 where)
            {
                if (!where.InBounds(map) || !checkedCells.Add(where))
                    return;
                AppendGraphicsCell(report, map, where);
                var room = where.GetRoom(map);
                report.Append(" Roofed=").Append(where.Roofed(map)).Append(" Fogged=").Append(where.Fogged(map))
                    .Append(" room proper=").Append(room?.ProperRoom)
                    .Append(" doorway=").Append(room?.IsDoorway)
                    .Append(" stair indoor override=").Append(StairWeatherMask.UseIndoorMaskAt(where, map))
                    .Append(" cloud mesh cell=").Append(meshMap is int id && id == map.uniqueID && meshCells != null
                        ? meshCells.Contains(where).ToString() : "unavailable");
            }
        }
        private static void AppendWeatherLayers(StringBuilder output, string role, WeatherDef weather)
        {
            if (weather == null)
                return;
            output.AppendLine().Append(role).Append(" weather=").Append(weather.defName).Append(" overlays=");
            if (AccessTools.Field(typeof(WeatherDef), "overlayClasses")?.GetValue(weather) is IEnumerable<Type> overlays)
                foreach (var overlay in overlays)
                    output.Append(overlay?.FullName).Append(' ');
        }

        [DebugAction("AASB2 Extended", "Inspect mountain placement", actionType = DebugActionType.ToolMap,
            allowedGameStates = AllowedGameStates.PlayingOnMap)]
        private static void InspectMountainPlacement()
        {
            var map = Find.CurrentMap;
            var upper = UI.MouseCell();
            if (map == null || !upper.InBounds(map))
                return;
            var output = new StringBuilder("Mountain placement")
                .AppendLine().Append("band contract=").Append(BandCompatibility.PortsReady)
                .Append(" frame guard=").Append(GlassDeckConstruction.Ready)
                .Append(" deck placement=").Append(CompatibilityStatus.FloorSettings?.EnablePlacement)
                .Append(" mountain glass=").Append(CompatibilityStatus.FloorSettings?.EnableMountainGlass)
                .Append(" mountain vents=").Append(CompatibilityStatus.FloorSettings?.EnableMountainVents);
            string deckFailure = GlassDeckConstruction.Rejection(map, upper, placement: true, out var lower);
            output.AppendLine().Append("glass support=").Append(deckFailure ?? "allowed")
                .Append(" vent support=").Append(VerticalVentOpening.Check(map, upper, null, out _) ?? "allowed");
            AppendCell(upper);
            if (lower.IsValid && lower.InBounds(map))
                AppendCell(lower);
            AppendPlacement(DefDatabase<TerrainDef>.GetNamedSilentFail(BandCompatibility.GlassDeck));
            AppendPlacement(DefDatabase<ThingDef>.GetNamedSilentFail("AASBExt_VerticalVent"));
            DiagnosticReports.Write("mountain-placement", output.ToString());

            void AppendCell(IntVec3 cell)
            {
                bool located = BandCompatibility.TryLocate(map, cell, out var local, out int band);
                var terrain = map.terrainGrid;
                var surface = terrain.BaseTerrainAt(cell);
                var roof = map.roofGrid.RoofAt(cell);
                output.AppendLine().Append(cell).Append(" logical=").Append(located ? local.ToString() : "-")
                    .Append(" band=").Append(band).Append(" level=").Append(BandCompatibility.Level(map, cell))
                    .Append(" top=").Append(terrain.TerrainAt(cell)?.defName).Append(" under=").Append(terrain.UnderTerrainAt(cell)?.defName)
                    .Append(" base=").Append(surface?.defName).Append(" foundation=").Append(terrain.FoundationAt(cell)?.defName)
                    .Append(" base passability=").Append(surface?.passability)
                    .Append(" base affordances=").Append(surface?.affordances == null ? "-" : string.Join(", ", surface.affordances))
                    .Append(" roof=").Append(roof?.defName).Append(" natural=").Append(roof?.isNatural).Append(" thick=").Append(roof?.isThickRoof)
                    .Append(" edifice=").Append(map.edificeGrid[cell]?.def?.defName).Append(" fogged=").Append(cell.Fogged(map));
            }

            void AppendPlacement(BuildableDef def)
            {
                if (def == null)
                {
                    output.AppendLine().Append("placement def unavailable");
                    return;
                }
                var report = GenConstruct.CanPlaceBlueprintAt(def, upper, Rot4.North, map, false);
                output.AppendLine().Append(def.defName).Append(" native placement=").Append(report.Accepted)
                    .Append(" reason=").Append(report.Reason)
                    .Append(" can build on terrain=").Append(GenConstruct.CanBuildOnTerrain(def, upper, map, Rot4.North));
            }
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
                .Append(" race=").Append(pawn.def.defName).Append(" kind=").Append(pawn.kindDef?.defName)
                .Append(" think tree=").Append(pawn.RaceProps.thinkTreeMain?.defName)
                .Append(" job load ID=").Append(job?.loadID)
                .Append(" job=").Append(job?.def?.defName).Append(" driver=").Append(pawn.jobs?.curDriver?.GetType().Name)
                .Append(" lord=").Append(lord?.LordJob?.GetType().Name)
                .Append(" toil=").Append(lord?.CurLordToil?.GetType().Name)
                .Append(" carried=").Append(pawn.carryTracker?.CarriedThing?.def?.defName)
                .AppendLine().Append("target A=").Append(target).Append(" B=").Append(job?.targetB)
                .Append(" C=").Append(job?.targetC);
            if (target.IsValid && target.Cell.InBounds(map))
                output.Append(" floor=").Append(BandCompatibility.Level(map, target.Cell))
                    .Append(" standable=").Append(target.Cell.Standable(map))
                    .Append(" can reserve=").Append(pawn.CanReserve(target))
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

        [DebugActionYielder]
        private static IEnumerable<DebugActionNode> SurfaceActions()
        {
            yield return new DebugActionNode("Inspect logical surface", DebugActionType.Action, InspectSurface)
            {
                category = "AASBExt.Trace.Category".Translate(),
                labelGetter = () => "AASBExt.Diagnostics.Geology".Translate(),
                visibilityGetter = () => Current.ProgramState == ProgramState.Playing &&
                    Find.CurrentMap is Map map && BandCompatibility.IsBanded(map)
            };
        }

        internal static void InspectSurface()
        {
            var map = Find.CurrentMap;
            if (!BandCompatibility.TrySurface(map, out var surface))
                return;
            bool exitGridActive = map.exitMapGrid?.MapUsesExitGrid == true;
            var output = new StringBuilder("[AASB2 Extended] Logical surface")
                .Append(" seed=").Append(Find.World.info.seedString).Append(" tile=").Append(map.Tile)
                .Append(" physical=").Append(map.Size).Append(" rect=").Append(surface)
                .Append(" exitGrid active=").Append(exitGridActive);
            var active = Find.Selector.SingleSelectedThing as Pawn;
            if (active?.Spawned == true && active.Map == map)
                output.AppendLine().Append("selected pawn: ").Append(active.ThingID)
                    .Append(" CanReachMapEdge=").Append(active.CanReachMapEdge());
            foreach (var owner in (IEnumerable<string>)Harmony.GetPatchInfo(AccessTools.PropertyGetter(typeof(ExitMapGrid),
                nameof(ExitMapGrid.MapUsesExitGrid)))?.Owners ?? Array.Empty<string>())
                output.Append(" exitGrid owner=").Append(owner);
            if (map.Tile.Valid && map.Tile.Tile?.Mutators != null)
                foreach (var mutator in map.Tile.Tile.Mutators)
                    output.Append(" mutator=").Append(mutator.defName);
            AppendEdge(output, map, "north", surface.minX, surface.maxZ, surface.Width, 1, 0, exitGridActive);
            AppendEdge(output, map, "south", surface.minX, surface.minZ, surface.Width, 1, 0, exitGridActive);
            AppendEdge(output, map, "west", surface.minX, surface.minZ, surface.Height, 0, 1, exitGridActive);
            AppendEdge(output, map, "east", surface.maxX, surface.minZ, surface.Height, 0, 1, exitGridActive);
            DiagnosticReports.Write("geology", output.ToString());
        }

        private static void AppendEdge(StringBuilder output, Map map, string name, int x, int z, int length, int dx, int dz,
            bool exitGridActive)
        {
            int standable = 0, physicalEdge = 0, physicalStandable = 0, fogged = 0, roofed = 0;
            int noRegion = 0, districtTouchesPhysicalEdge = 0, colonyReachable = 0, exitMarked = 0;
            var noColonyPath = new List<IntVec3>(3);
            for (int step = 0; step < length; step++)
            {
                var cell = new IntVec3(x + dx * step, 0, z + dz * step);
                bool walkable = cell.Standable(map);
                bool atPhysicalEdge = cell.x == 0 || cell.z == 0 ||
                    cell.x == map.Size.x - 1 || cell.z == map.Size.z - 1;
                if (cell.Fogged(map))
                    fogged++;
                if (map.roofGrid.RoofAt(cell) != null)
                    roofed++;
                if (exitGridActive && map.exitMapGrid.IsExitCell(cell))
                    exitMarked++;
                if (walkable)
                {
                    standable++;
                    var region = cell.GetRegion(map, RegionType.Set_Passable);
                    if (region == null)
                        noRegion++;
                    else if (region.District?.TouchesMapEdge == true)
                        districtTouchesPhysicalEdge++;
                    if (map.reachability.CanReachColony(cell))
                        colonyReachable++;
                    else if (noColonyPath.Count < 3)
                        noColonyPath.Add(cell);
                }
                if (atPhysicalEdge)
                {
                    physicalEdge++;
                    if (walkable)
                        physicalStandable++;
                }
            }
            output.AppendLine().Append(name).Append(" logical standable=").Append(standable).Append('/').Append(length)
                .Append(" physical-edge overlap=").Append(physicalEdge)
                .Append(" standable on both=").Append(physicalStandable)
                .Append(" fogged=").Append(fogged).Append(" roofed=").Append(roofed)
                .Append(" standable without region=").Append(noRegion)
                .Append(" region district touches physical edge=").Append(districtTouchesPhysicalEdge)
                .Append(" colony reachable=").Append(colonyReachable).Append(" exit cells=").Append(exitMarked)
                .Append(" unreachable examples=").AppendJoin(", ", noColonyPath);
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
