using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Verse;

namespace AASB2ExtendedCompatibility
{
    public sealed partial class FloorPrototypeSettings
    {
        public bool CompactPsycastTargets = true;
        public bool CompactPsycastEffects = true;
        public bool CompactPsycastApproach = true;
        public bool NativePsycastDelivery = true;
        public bool NativePsycastAuras = true;
        private int compactPsycastSettingsVersion;
        private readonly Dictionary<string, bool> legacyPsycastSettings = new();
        private static readonly string[] LegacyPsycastKeys =
        {
            "enableVefNativeBlink",
            "enableVpeDirectPsycasts",
            "enableVpeAreaPsycasts",
            "enableVpeGravImpact",
            "enableVpeCycloneWind",
            "enableVpeCellImpact",
            "enableVpeProjectiles",
            "enableVpeChains",
            "enableVpeBeams",
            "enableVpeSustainedBeams",
            "enableVpeGrowingFront",
            "enableVpeSkyfallArea",
            "enableVpeOverhead",
            "enableRoyaltySelectedArea",
            "enableRoyaltyBoundedEffects",
            "enableVpeRangeProjection",
            "enableVpeContactApproach",
            "enableVpeSelectedArea",
            "enableVpeItemTargeting",
            "enableReviewedVefAddons",
            "enableReviewedRoyaltyAddons",
            "enableVefStockTargeting",
            "enableVpePlacements",
            "enableVpeTeleports",
            "enableVpePairedArea",
            "enableVpeCombatJumps",
            "enableVpeCastPositions",
        };

        private bool LegacyEnabled(params string[] keys) => keys.All(key => legacyPsycastSettings[key]);

        private void ExposePsycastSettings()
        {
            bool loading = Scribe.mode == LoadSaveMode.LoadingVars;
            foreach (var key in LegacyPsycastKeys)
            {
                bool value = !legacyPsycastSettings.TryGetValue(key, out bool previous) || previous;
                Scribe_Values.Look(ref value, key, true, true);
                if (loading)
                    legacyPsycastSettings[key] = value;
            }
            Scribe_Values.Look(ref compactPsycastSettingsVersion, "compactPsycastSettingsVersion", 0);
            Scribe_Values.Look(ref CompactPsycastTargets, "compactPsycastTargets", true);
            Scribe_Values.Look(ref CompactPsycastEffects, "compactPsycastEffects", true);
            Scribe_Values.Look(ref CompactPsycastApproach, "compactPsycastApproach", true);
            int revision = compactPsycastSettingsVersion;
            if (loading && revision < 2)
            {
                NativePsycastDelivery = LegacyEnabled("enableVpeProjectiles", "enableVpeChains", "enableVpeBeams");
                NativePsycastAuras = LegacyEnabled("enableVpeAreaPsycasts");
            }
            Scribe_Values.Look(ref NativePsycastDelivery, "nativePsycastDelivery", NativePsycastDelivery, true);
            Scribe_Values.Look(ref NativePsycastAuras, "nativePsycastAuras", NativePsycastAuras, true);
            if (loading && revision == 0)
            {
                CompactPsycastTargets = LegacyEnabled("enableVpeDirectPsycasts", "enableVefStockTargeting");
                CompactPsycastEffects = LegacyEnabled("enableVpeProjectiles", "enableVpePlacements", "enableVpeAreaPsycasts", "enableVefNativeBlink");
                CompactPsycastApproach = LegacyEnabled("enableVpeContactApproach");
            }
            if (loading)
                compactPsycastSettingsVersion = 2;
        }
    }

    internal static partial class PsycastCompatibility
    {
        internal const string Framework = "oskarpotocki.vanillafactionsexpanded.core";
        internal static bool Ready { get; set; }
        internal static string Failure { get; set; }
        internal static (bool, bool, bool) appliedSettings;
        internal static (bool, bool) appliedExtras;
        internal static readonly List<string> OptionalFailures = new();
        internal static string Status => Failure ?? (Ready ? "native dispatch active" : "inactive");

        internal static void DrawSettings(Listing_Standard listing, FloorPrototypeSettings settings)
        {
            if (!ModsConfig.IsActive(Framework))
                return;
            listing.CheckboxLabeled("AASBExt.Psycasts.Targets".Translate(), ref settings.CompactPsycastTargets);
            listing.CheckboxLabeled("AASBExt.Psycasts.Effects".Translate(), ref settings.CompactPsycastEffects);
            listing.CheckboxLabeled("AASBExt.Psycasts.Approach".Translate(), ref settings.CompactPsycastApproach);
            listing.CheckboxLabeled("AASBExt.Psycasts.Delivery".Translate(), ref settings.NativePsycastDelivery);
            listing.CheckboxLabeled("AASBExt.Psycasts.Auras".Translate(), ref settings.NativePsycastAuras);
            foreach (var reasonText in OptionalFailures)
                listing.Label("AASBExt.Status.Contract".Translate(reasonText));
            if (Failure is string reason)
                listing.Label("AASBExt.Status.Contract".Translate(reason));
            if (appliedSettings != (settings.CompactPsycastTargets, settings.CompactPsycastEffects, settings.CompactPsycastApproach) ||
                appliedExtras != (settings.NativePsycastDelivery, settings.NativePsycastAuras))
                listing.Label("AASBExt.Settings.RestartPending".Translate());
        }
    }
}
