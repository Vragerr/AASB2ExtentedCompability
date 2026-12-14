using System;
using System.Collections.Generic;
using System.Text;
using RimWorld;
using Verse;

namespace AASB2ExtendedCompatibility
{
    internal static class VerticalVentOpening
    {
        internal static string Check(Map map, IntVec3 upper, Thing ignore, out IntVec3 lower)
        {
            lower = IntVec3.Invalid;
            if (!BandCompatibility.IsBanded(map) || !upper.InBounds(map) ||
                !BandCompatibility.TryAdjacent(map, upper, false, out lower) || !lower.InBounds(map) ||
                BandCompatibility.Level(map, upper) != BandCompatibility.Level(map, lower) + 1)
                return "AASBExt.Vent.NoPair";

            var roof = map.roofGrid.RoofAt(lower);
            if (MountainFloor.IsMountainPair(map, upper, roof))
            {
                if (!BandCompatibility.PortsReady)
                    return "AASBExt.Mountain.Unavailable";
                if (CompatibilityStatus.FloorSettings?.EnableMountainVents == false)
                    return "AASBExt.Mountain.VentDisabled";
                string error = MountainFloor.Rejection(map, upper, lower);
                if (error != null)
                    return error;
            }
            else
            {
                if (BandCompatibility.Level(map, lower) < 0)
                    return "AASBExt.Vent.NoPair";
                var grid = map.terrainGrid;
                if (roof == null || (grid.TerrainAt(upper)?.defName != "AB_RoofSurface" &&
                    grid.UnderTerrainAt(upper)?.defName != "AB_RoofSurface" &&
                    grid.BaseTerrainAt(upper)?.defName != "AB_RoofSurface"))
                    return "AASBExt.Vent.RequiresConstructedRoof";
            }

            if (map.edificeGrid[lower]?.def.Fillage == FillCategory.Full)
                return "AASBExt.Vent.BlockedBelow";
            foreach (var thing in upper.GetThingList(map))
                if (thing is Building building && thing != ignore &&
                    (building.def.Fillage != FillCategory.None || building.def.coversFloor))
                    return "AASBExt.Vent.BlockedAbove";
            return null;
        }
    }

    public sealed class PlaceWorker_VerticalVent : PlaceWorker
    {
        public override AcceptanceReport AllowsPlacing(BuildableDef checkingDef, IntVec3 loc, Rot4 rot, Map map,
            Thing thingToIgnore = null, Thing thing = null)
        {
            var error = VerticalVentOpening.Check(map, loc, thingToIgnore ?? thing, out _);
            return error == null ? (AcceptanceReport)true : new AcceptanceReport(error.Translate());
        }
    }

    public sealed class Building_VerticalVent : Building
    {
        private int lastUpdate = -1;
        private float lastExchange, lastAboveBefore, lastBelowBefore, lastAboveAfter, lastBelowAfter;
        private int lastInterval, lastAppliedTick = -1;
        private long scheduledChecks, geometryChecks, roomLookups, heatExchanges;
        private string lastBlock;
        private string inspectText;
        private bool inspectOpen;
        private LoadedLanguage inspectLanguage;
        private TemperatureDisplayMode inspectTemperatureMode;

        private const float VanillaVentPower = 14f;

        public override void SpawnSetup(Map map, bool respawningAfterLoad)
        {
            base.SpawnSetup(map, respawningAfterLoad);
            map.GetComponent<VerticalVentExchange>().Register(this);
        }

        public override void DeSpawn(DestroyMode mode = DestroyMode.Vanish)
        {
            Map?.GetComponent<VerticalVentExchange>().Unregister(this);
            base.DeSpawn(mode);
        }

        private string State(out Room above, out Room below, out IntVec3 lower,
            bool includeBlockedRooms = false, bool scheduler = false)
        {
            above = below = null;
            lower = IntVec3.Invalid;
            if (!Spawned)
                return "AASBExt.Vent.NoPair";
            string unavailable = CompatibilityStatus.FloorSettings?.EnableVentExchange == false ? "AASBExt.Vent.Disabled" :
                !FlickUtility.WantsToBeOn(this) ? "AASBExt.Vent.Closed" : null;
            if (unavailable != null && !includeBlockedRooms)
                return unavailable;
            if (scheduler)
                geometryChecks++;
            var error = VerticalVentOpening.Check(Map, Position, this, out lower);
            if (error != null && !includeBlockedRooms)
                return error;
            if (lower.InBounds(Map))
            {
                if (scheduler)
                    roomLookups += 2;
                above = Position.GetRoom(Map);
                below = lower.GetRoom(Map);
            }
            if (unavailable != null)
                return unavailable;
            if (error != null)
                return error;
            if (above == null || above.IsDoorway)
                return "AASBExt.Vent.EncloseAbove";
            if (below == null || below.IsDoorway)
                return "AASBExt.Vent.EncloseBelow";
            if (above == below || above.UsesOutdoorTemperature && below.UsesOutdoorTemperature ||
                above.CellCount < 1 || below.CellCount < 1)
                return "AASBExt.Vent.NoPair";
            return null;
        }

        public override string GetInspectString()
        {
            var original = base.GetInspectString();
            bool open = FlickUtility.WantsToBeOn(this);
            var language = LanguageDatabase.activeLanguage;
            var temperatureMode = Prefs.TemperatureMode;
            if (inspectText == null || inspectOpen != open || inspectLanguage != language ||
                inspectTemperatureMode != temperatureMode)
            {
                inspectOpen = open;
                inspectLanguage = language;
                inspectTemperatureMode = temperatureMode;
                string state = (open ? "AASBExt.Vent.Open" : "AASBExt.Vent.Closed").Translate();
                string exchange = lastAppliedTick < 0 ? "AASBExt.Vent.NoTransfer".Translate() :
                    "AASBExt.Vent.LastActualTransfer".Translate(lastAboveAfter.ToStringTemperature(),
                        lastBelowAfter.ToStringTemperature());
                inspectText = state + "\n" + exchange;
            }
            return string.IsNullOrEmpty(original) ? inspectText : original + "\n" + inspectText;
        }

        internal void Exchange(int now, int interval)
        {
            if (lastUpdate == now)
                return;
            scheduledChecks++;
            int duration = lastUpdate < 0 || lastUpdate > now ? interval : Math.Min(interval, now - lastUpdate);
            lastInterval = lastUpdate < 0 ? 0 : now - lastUpdate;
            lastUpdate = now;
            lastBlock = State(out var above, out var below, out _, scheduler: true);
            if (lastBlock != null)
                return;
            int aboveSize = above.CellCount;
            int belowSize = below.CellCount;
            float aboveTemp = above.Temperature;
            float belowTemp = below.Temperature;
            bool aboveOutdoor = above.UsesOutdoorTemperature;
            bool belowOutdoor = below.UsesOutdoorTemperature;
            var delta = (double)aboveTemp - belowTemp;
            // Verse takes the mean of both temperatures, but caps and changes indoor rooms only.
            int limit = aboveOutdoor ? belowSize : belowOutdoor ? aboveSize : Math.Min(aboveSize, belowSize);
            double baseline = 0.5 * Math.Min(VanillaVentPower, limit);
            // Vacuum already weakens the corresponding indoor cooling side in the native vent.
            bool vacuum = Map.Biome.inVacuum;
            double aboveRate = aboveOutdoor ? 0 : (vacuum && delta > 0 ? 0.1 : 1) / aboveSize;
            double belowRate = belowOutdoor ? 0 : (vacuum && delta < 0 ? 0.1 : 1) / belowSize;
            double inverseCapacity = aboveRate + belowRate;
            double conductance = duration == VerticalVentExchange.DefaultInterval ? baseline :
                (1.0 - Math.Pow(Math.Max(0.0, 1.0 - baseline * inverseCapacity),
                    duration / (double)VerticalVentExchange.DefaultInterval)) / inverseCapacity;
            double exchange = delta * conductance;
            if (!double.IsFinite(exchange) || Math.Abs(exchange) > float.MaxValue)
                return;
            if (exchange == 0)
                return;
            inspectText = null;
            heatExchanges++;
            lastAppliedTick = now;
            lastAboveBefore = aboveTemp;
            lastBelowBefore = belowTemp;
            if (!aboveOutdoor)
                above.Temperature = (float)(aboveTemp - exchange * aboveRate);
            if (!belowOutdoor)
                below.Temperature = (float)(belowTemp + exchange * belowRate);
            lastExchange = (float)exchange;
            lastAboveAfter = above.Temperature;
            lastBelowAfter = below.Temperature;
        }

        internal void AppendReport(StringBuilder output, int nextTick)
        {
            var state = State(out var above, out var below, out var lower, includeBlockedRooms: true);
            output.AppendLine().Append(ThingID).Append(" upper=").Append(Position).Append(" lower=").Append(lower)
                .Append(" roof=").Append(lower.IsValid && lower.InBounds(Map) ? Map.roofGrid.RoofAt(lower)?.defName : "-")
                .Append(" state=").Append(state ?? "exchange")
                .Append(" upper room=").Append(above?.ID).Append(" temperature=").Append(above?.Temperature)
                .Append(" cells=").Append(above?.CellCount)
                .Append(" lower room=").Append(below?.ID).Append(" temperature=").Append(below?.Temperature)
                .Append(" cells=").Append(below?.CellCount)
                .Append(" scheduled checks=").Append(scheduledChecks).Append(" geometry checks=").Append(geometryChecks)
                .Append(" room lookups=").Append(roomLookups).Append(" heat transfers=").Append(heatExchanges)
                .Append(" last scheduled tick=").Append(lastUpdate).Append(" last transfer tick=").Append(lastAppliedTick)
                .Append(" next scheduled tick=").Append(nextTick).Append(" last actual interval=").Append(lastInterval)
                .Append(" last block=").Append(lastBlock ?? "-").Append(" last exchange (cell °C)=").Append(lastExchange);
            if (lastAppliedTick >= 0)
                output.Append(" last transfer upper before/after=").Append(lastAboveBefore).Append('/').Append(lastAboveAfter)
                    .Append(" lower before/after=").Append(lastBelowBefore).Append('/').Append(lastBelowAfter);
        }
    }

    public sealed class VerticalVentExchange : MapComponent
    {
        internal const int MinInterval = 30;
        // The native vent commits power 14 every 250 ticks. Larger batched
        // intervals require temperature steps larger than one native exchange.
        internal const int MaxInterval = 250;
        internal const int DefaultInterval = 250;
        private const int IntervalStep = 10;
        private readonly HashSet<Building_VerticalVent> registered = new();
        private List<Building_VerticalVent>[] phases;
        private int interval, lastRawInterval;

        public VerticalVentExchange(Map map) : base(map) { }

        internal static int NormalizeInterval(int value) =>
            ((Math.Clamp(value, MinInterval, MaxInterval) + IntervalStep / 2) / IntervalStep) * IntervalStep;

        private static int RawInterval => CompatibilityStatus.FloorSettings?.VentUpdateInterval ?? DefaultInterval;
        private static int ConfiguredInterval => NormalizeInterval(RawInterval);

        internal void Register(Building_VerticalVent vent)
        {
            if (!registered.Add(vent))
                return;
            if (phases == null)
                ApplyInterval(RawInterval);
            else
                AddToPhase(vent);
        }

        internal void Unregister(Building_VerticalVent vent)
        {
            if (registered.Remove(vent))
                phases[Phase(vent)]?.Remove(vent);
        }

        private int Phase(Building_VerticalVent vent) => Phase(vent, interval);

        private static int Phase(Building_VerticalVent vent, int periodTicks)
        {
            uint id = unchecked((uint)vent.thingIDNumber);
            uint period = (uint)periodTicks;
            // Fold in the quotient: IDs separated by an entire period no longer share one phase.
            return (int)((id % period + id / period) % period);
        }

        private void AddToPhase(Building_VerticalVent vent) =>
            (phases[Phase(vent)] ??= new List<Building_VerticalVent>()).Add(vent);

        private void ApplyInterval(int raw)
        {
            lastRawInterval = raw;
            int period = NormalizeInterval(raw);
            if (phases != null && interval == period)
                return;
            interval = period;
            phases = new List<Building_VerticalVent>[interval];
            foreach (var vent in registered)
                AddToPhase(vent);
        }

        public override void MapComponentTick()
        {
            if (registered.Count == 0 || CompatibilityStatus.FloorSettings?.EnableVentExchange == false)
                return;
            int raw = RawInterval;
            if (raw != lastRawInterval)
                ApplyInterval(raw);
            int now = Find.TickManager.TicksGame;
            var vents = phases[now % interval];
            if (vents == null)
                return;
            foreach (var vent in vents)
                vent.Exchange(now, interval);
        }

        internal void SaveReport()
        {
            var output = new StringBuilder("Vertical ventilation grates (phase by thing ID)")
                .Append(" interval=").Append(ConfiguredInterval)
                .Append(" grates=").Append(registered.Count);
            output.Append(" applied interval=").Append(interval);
            int now = Find.TickManager.TicksGame;
            int period = ConfiguredInterval;
            foreach (var vent in registered)
            {
                int next = now + 1 + (Phase(vent, period) - (now + 1) % period + period) % period;
                vent.AppendReport(output, CompatibilityStatus.FloorSettings?.EnableVentExchange == false ? -1 : next);
            }
            DiagnosticReports.Write("vertical-ventilation", output.ToString());
        }
    }
}