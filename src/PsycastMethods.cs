using System;
using System.Linq;
using AsAboveSoBelow;
using HarmonyLib;
using Verse;
using Ability = VEF.Abilities.Ability;

namespace AASB2ExtendedCompatibility
{
    [StaticConstructorOnStartup]
    internal static class PsycastStartup
    {
        static PsycastStartup()
        {
            if (ModsConfig.IsActive(PsycastCompatibility.Framework) && ModsConfig.IsActive("astryl.asabovesobelow2"))
                LongEventHandler.ExecuteWhenFinished(() => PsycastMethods.Install(
                    ModsConfig.IsActive("vanillaexpanded.vpsycastse"), ModsConfig.IsActive("sarg.alphaanimals"),
                    ModsConfig.IsActive("vpe.luminis.sentinel")));
        }
    }

    internal static class PsycastMethods
    {
        private const string Owner = CompatibilityStatus.HarmonyId + ".psycasts";
        internal static bool Direct, Approach, Areas, Delivery, Aura;

        internal static void Install(bool vpe, bool alpha, bool beacon)
        {
            var settings = CompatibilityStatus.FloorSettings;
            PsycastCompatibility.appliedSettings = (settings.CompactPsycastTargets,
                settings.CompactPsycastEffects, settings.CompactPsycastApproach);
            PsycastCompatibility.appliedExtras = (settings.NativePsycastDelivery, settings.NativePsycastAuras);
            var framework = typeof(Ability).Module.ModuleVersionId;
            if (framework != new Guid("f4c8a755-d9ce-4c8b-ad0b-ebf9cb8c3eda") &&
                framework != new Guid("bb1f3d67-e4b8-4c90-af21-e4d45419162c") &&
                framework != new Guid("ad8cfee0-8727-48fa-a5b4-50a77cb29302") ||
                typeof(ABShaft).Module.ModuleVersionId != new Guid("2b17a38e-90bb-4621-8a32-bcf4fd445b98"))
            {
                PsycastCompatibility.Failure = "Unsupported VEF or AASB2 build.";
                return;
            }

            Feature("saved-state", PsycastCommit.InstallRecovery);
            if (settings.CompactPsycastTargets || settings.CompactPsycastApproach ||
                settings.NativePsycastDelivery || settings.CompactPsycastEffects)
            {
                Direct = settings.CompactPsycastTargets;
                Approach = settings.CompactPsycastApproach;
                if (!Feature("targeting", PsycastGeometry.Install) || !Feature("commit", PsycastCommit.Install))
                {
                    Direct = Approach = false;
                    PsycastCompatibility.Failure = PsycastCompatibility.OptionalFailures.Last();
                }
                else
                {
                    Delivery = settings.NativePsycastDelivery && Feature("projectiles", PsycastLaunch.Install);
                    Areas = settings.CompactPsycastEffects && Feature("areas", PsycastAreas.Install);
                    if (Areas || Delivery)
                        PsycastAreas.ImpactReady = Feature("blast cells", PsycastAreas.InstallBlastCells);
                    if (Delivery)
                    {
                        PsycastLaunch.InstallContinuations(vpe, alpha);
                        PsycastAreas.InstallContinuations(vpe);
                    }
                }
            }
            Aura = settings.NativePsycastAuras &&
                ((beacon && Feature("aura", PsycastAreas.InstallAura)) |
                 (vpe && Feature("linked recipients", PsycastAreas.InstallLinks)));
            PsycastCompatibility.Ready = Direct || Approach || Areas || Delivery || Aura;
        }

        internal static bool Feature(string feature, Action<Harmony> install)
        {
            var harmony = new Harmony(Owner + "." + feature.Replace(' ', '-'));
            try
            {
                install(harmony);
                return true;
            }
            catch (Exception error)
            {
                harmony.UnpatchAll(harmony.Id);
                string failure = error.GetBaseException().Message;
                PsycastCompatibility.OptionalFailures.Add(feature + " вЂ” " + failure);
                IntegrationStatus.NoteFailure("Psycasts", feature, error);
                return false;
            }
        }

        internal static HarmonyMethod Hook(Type type, string name, int priority = Priority.Last) =>
            new HarmonyMethod(AccessTools.DeclaredMethod(type, name)) { priority = priority };

        internal static bool SameFloor(ABBandMap bands, IntVec3 origin, IntVec3 cell) =>
            !bands.InGutter(cell) && bands.BandOf(origin) == bands.BandOf(cell);
    }
}
