using Verse;

namespace AASB2ExtendedCompatibility
{
    public sealed partial class FloorPrototypeSettings : ModSettings
    {
        public bool EnablePlacement = true;
        public bool CompactStairRoof;
        public bool EnableStairWeatherMask = true;
        public bool EnableMountainGlass = true;
        public bool EnableMountainVents = true;
        public bool EnableMountainArtificialLight = true;
        public bool EnableMiliraFlight = true;
        public bool EnableProjectileFlight = true;
        public bool EnableSearchlight = true;
        public bool EnableCeleTechTurrets = true;
        public bool ShowLowerFloorFog = true;
        public bool EnableScatterGeometry = true;
        public bool EnableVisual = true;
        public bool EnableDynamicProjection = true;
        public bool EnableDamageIndicators = true;
        public bool EnableFactoryPorts = true;
        public bool EnableDubsSkylights = true;
        // Retain the pre-DEV preference for settings compatibility. Startup uses the new opt-in.
        public bool EnableRimefellerRisers = true;
        public bool EnableDbhRiserRecovery = true;
        public bool EnableDchRisers = true;
        public bool EnableSkiptech = true;
        public bool EnableGlassLight = true;
        public bool EnableVentExchange = true;
        public int VentUpdateInterval = VerticalVentExchange.DefaultInterval;
        public bool ProtectColumnPipes = true;
        public bool ProtectMountedSkipdoors = true;
        public bool GuardMissingSilhouettes = true;
        public bool LimitAnimaTrees;
        public int MaxAnimaTrees = 1;
        public bool AnimaSurfaceOnly;

        public override void ExposeData()
        {
            Scribe_Values.Look(ref EnablePlacement, "enableExperimentalFloorPlacement", true, true);
            Scribe_Values.Look(ref CompactStairRoof, "compactStairRoof", false);
            Scribe_Values.Look(ref EnableStairWeatherMask, "enableStairWeatherMask", true, true);
            Scribe_Values.Look(ref EnableMountainGlass, "enableMountainGlass", true);
            Scribe_Values.Look(ref EnableMountainVents, "enableMountainVents", true);
            Scribe_Values.Look(ref EnableMountainArtificialLight, "enableMountainArtificialLight", true, true);
            Scribe_Values.Look(ref EnableScatterGeometry, "enableScatterGeometry", true, true);
            Scribe_Values.Look(ref EnableProjectileFlight, "enableProjectileFlight", true, true);
            Scribe_Values.Look(ref EnableSearchlight, "enableSearchlight", true);
            Scribe_Values.Look(ref EnableCeleTechTurrets, "enableCeleTechTurrets", true);
            Scribe_Values.Look(ref ShowLowerFloorFog, "showLowerFloorFog", true);
            Scribe_Values.Look(ref EnableMiliraFlight, "enableMiliraFlight", true, true);
            ExposePsycastSettings();
            Scribe_Values.Look(ref EnableVisual, "enableExperimentalGlassTerrainView", true, true);
            Scribe_Values.Look(ref EnableDynamicProjection, "enableDynamicProjection", EnableVisual, true);
            Scribe_Values.Look(ref EnableDamageIndicators, "enableDamageIndicators", true);
            Scribe_Values.Look(ref EnableFactoryPorts, "enableVerticalFactoryPorts", true, true);
            Scribe_Values.Look(ref EnableDubsSkylights, "enableDubsSkylights", true);
            Scribe_Values.Look(ref EnableRimefellerRisers, "enableRimefellerRisers", true);
            Scribe_Values.Look(ref EnableDbhRiserRecovery, "enableDbhRiserRecovery", true);
            Scribe_Values.Look(ref EnableDchRisers, "enableDchRisers", true);
            Scribe_Values.Look(ref EnableSkiptech, "enableSkiptech", true);
            Scribe_Values.Look(ref EnableGlassLight, "enableGlassLight", true);
            Scribe_Values.Look(ref EnableVentExchange, "enableVentExchange", true);
            Scribe_Values.Look(ref VentUpdateInterval, "ventUpdateInterval", VerticalVentExchange.DefaultInterval);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                VentUpdateInterval = VerticalVentExchange.NormalizeInterval(VentUpdateInterval);
            Scribe_Values.Look(ref ProtectMountedSkipdoors, "protectMountedSkipdoors", true);
            Scribe_Values.Look(ref GuardMissingSilhouettes, "guardMissingSilhouettes", true);
            Scribe_Values.Look(ref ProtectColumnPipes, "protectColumnPipes", true);
            Scribe_Values.Look(ref LimitAnimaTrees, "limitAnimaTrees", false);
            Scribe_Values.Look(ref MaxAnimaTrees, "maxAnimaTrees", 1);
            Scribe_Values.Look(ref AnimaSurfaceOnly, "animaSurfaceOnly", false);
            MaxAnimaTrees = UnityEngine.Mathf.Clamp(MaxAnimaTrees, 1, 50);
        }
    }
}
