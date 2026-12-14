using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using LudeonTK;
using Verse;

namespace AASB2ExtendedCompatibility
{
    internal static class IntegrationStatus
    {
        private static readonly Dictionary<string, string> Failures = new Dictionary<string, string>();

        internal static void NoteFailure(string adapter, string method, Exception error) =>
            Failures[adapter + " / " + method] = error.GetBaseException().Message;

        internal static bool Registered(System.Reflection.MethodBase method, string owner, System.Reflection.MethodInfo patch = null)
        {
            var info = method == null ? null : Harmony.GetPatchInfo(method);
            return info != null && info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)
                .Any(entry => entry.owner == owner && (patch == null || entry.PatchMethod == patch));
        }

        private static void Append(StringBuilder output, string title, string owner, int required,
            string[] dependencies, bool setting = true, bool targetDef = true, bool failed = false)
        {
            string status = null;
            foreach (var package in dependencies)
            {
                var installed = ModLister.GetModWithIdentifier(package, false);
                output.AppendLine().Append("  ").Append(package).Append(" version=").Append(installed?.ModVersion ?? "-")
                    .Append(" active=").Append(ModsConfig.IsActive(package));
                if (!ModsConfig.IsActive(package) && status == null)
                    status = installed == null ? "MOD_NOT_INSTALLED" : "MOD_NOT_ACTIVE";
            }
            var targets = Harmony.GetAllPatchedMethods().Where(method => Registered(method, owner)).ToList();
            if (status == null)
                status = !setting ? "DISABLED_BY_SETTING" : !targetDef ? "TARGET_DEF_MISSING" :
                    targets.Count >= required ? "ACTIVE" : targets.Count > 0 ? "PARTIALLY_ACTIVE" :
                    failed ? "PATCH_INSTALL_FAILED" : "CONTRACT_MISMATCH";
            output.AppendLine().Append(title).Append(" ").Append(status).Append(" owner=").Append(owner)
                .Append(" observed=").Append(targets.Count).Append('/').Append(required);
            foreach (var method in targets)
                output.AppendLine().Append("  ").Append(method.DeclaringType?.FullName).Append('.').Append(method)
                                        .Append(" assembly=").Append(method.DeclaringType?.Assembly.GetName().Version)
                    .Append(" other patches=").Append(OtherPatches(method, owner));
        }

        private static string OtherPatches(System.Reflection.MethodBase method, string owner)
        {
            var info = Harmony.GetPatchInfo(method);
            if (info == null)
                return "-";
            return string.Join(", ", info.Prefixes.Select(p => (Kind: "prefix", Patch: p))
                .Concat(info.Postfixes.Select(p => (Kind: "postfix", Patch: p)))
                .Concat(info.Transpilers.Select(p => (Kind: "transpiler", Patch: p)))
                .Concat(info.Finalizers.Select(p => (Kind: "finalizer", Patch: p)))
                .Where(entry => entry.Patch.owner != owner)
                .Select(entry => entry.Kind + " " + entry.Patch.owner + "/" + entry.Patch.PatchMethod.Name +
                    " priority=" + entry.Patch.priority));
        }

        [DebugAction("AASB2 Extended", "Log integration status")]
        internal static void LogStatus()
        {
            var report = new StringBuilder("[AASB2 Extended] Integration status");
            report.AppendLine().Append("Psycasts: ").Append(PsycastCompatibility.Status);
            report.AppendLine().Append("Projectile flight: ").Append(BandProjectileFlight.Status);
            report.AppendLine().Append(AsAboveSoBelow.ABBandArrivals.CounterReport());
            report.AppendLine().Append("Lower-floor fog: ").Append(OpenAirFog.Status);
            var factory = new[] { "astryl.asabovesobelow2", "vanillaexpanded.vfefactory" };
            var owner = CompatibilityStatus.HarmonyId;
            Append(report, "Receiving-side wild miss", owner + ".projectile-wild-miss", 2,
                new[] { "astryl.asabovesobelow2" }, setting: BandProjectileFlight.Enabled);
            Append(report, "Searchlight cast and attachment", owner + ".searchlight", 2,
                new[] { "astryl.asabovesobelow2", BandSearchlight.Package },
                setting: CompatibilityStatus.FloorSettings?.EnableSearchlight == true);
            Append(report, "Factory transfer", owner + ".factory-ports", 7, factory,
                setting: CompatibilityStatus.FloorSettings?.EnableFactoryPorts == true,
                targetDef: DefDatabase<ResearchProjectDef>.GetNamedSilentFail("VFE_BasicFactories") != null,
                failed: Failures.Keys.Any(key => key.StartsWith("Factory transfer")));
            Append(report, "Factory presentation", owner + ".factory-ui", 2, factory,
                failed: Failures.Keys.Any(key => key.StartsWith("Factory presentation")));
            Append(report, "Factory cargo return", owner + ".factory-return", 1, factory);
            Append(report, "Glass dynamic", owner + ".glass-dynamic", 1, new[] { "astryl.asabovesobelow2" },
                setting: CompatibilityStatus.FloorSettings?.EnableVisual == true);
            Append(report, "Glass direct submissions", owner + ".glass-direct", 1, new[] { "astryl.asabovesobelow2" },
                setting: CompatibilityStatus.FloorSettings?.EnableVisual == true);
            Append(report, "Milira flight", MiliraFlightCompatibility.Owner, 7,
                new[] { "astryl.asabovesobelow2", MiliraFlightCompatibility.Package },
                setting: MiliraFlightCompatibility.EnabledAtStartup,
                failed: Failures.Keys.Any(key => key.StartsWith("Milira flight")));
            report.AppendLine().Append("Mountain glass=").Append(CompatibilityStatus.FloorSettings?.EnableMountainGlass)
                .Append(" vent=").Append(CompatibilityStatus.FloorSettings?.EnableMountainVents)
                .Append(" artificial light=").Append(GlassLightTransfer.MountainEnabled && GlassLightTransfer.Enabled)
                .Append(" raw GlowGrid contract=").Append(GlassLightTransfer.MountainContractReady)
                .Append(" band contracts=").Append(BandCompatibility.PortsReady)
                .Append(" frame guard=").Append(GlassDeckConstruction.Ready)
                .Append(" compact stairs=").Append(CompatibilityStatus.FloorSettings?.CompactStairRoof)
                .Append(" stair contract=").Append(StairRoofCompatibility.Ready);
            Append(report, "Ordinary melee commit", owner + ".melee-commit", 1, new[] { "astryl.asabovesobelow2" });
            Append(report, "Glass gameplay light transfer", owner + ".glass-light-transfer", 2,
                new[] { "astryl.asabovesobelow2" },
                setting: GlassLightTransfer.Enabled,
                failed: Failures.Keys.Any(key => key.StartsWith("Glass light transfer")));
            Append(report, "Glass native RGB", owner + ".glass-rgb", 1, new[] { "astryl.asabovesobelow2" },
                setting: CompatibilityStatus.FloorSettings?.EnableVisual == true,
                failed: Failures.Keys.Any(key => key.StartsWith("Glass native RGB")));
            Append(report, "Glass invalidation", owner + ".glass-dirty", 1, new[] { "astryl.asabovesobelow2" },
                setting: CompatibilityStatus.FloorSettings?.EnableVisual == true);
            Append(report, "Dubs Skylights glass", owner + ".skylights", 2,
                new[] { "astryl.asabovesobelow2", "dubwise.dubsskylights" },
                setting: CompatibilityStatus.FloorSettings?.EnableDubsSkylights != false);
            Append(report, "Factory band boundary", owner + ".bands", 1, factory);
            Append(report, "Anima tree limits", owner + ".anima", 2,
                new[] { "astryl.asabovesobelow2", "ludeon.rimworld.royalty" },
                setting: CompatibilityStatus.FloorSettings?.LimitAnimaTrees == true ||
                    CompatibilityStatus.FloorSettings?.AnimaSurfaceOnly == true,
                targetDef: DefDatabase<ThingDef>.GetNamedSilentFail("Plant_TreeAnima") != null,
                failed: Failures.Keys.Any(key => key.StartsWith("Anima tree limits")));
            Append(report, "Skipdoor Menu older-save transporter", owner + ".skipdoor-menu-load", 1,
                new[] { SkipdoorMenuLoad.Package },
                failed: Failures.Keys.Any(key => key.StartsWith("Skipdoor Menu older-save transporter")));
            Append(report, "Skipdoor Unlimited ownership", owner + ".skipdoor-unlimited", 1,
                new[] { "astryl.asabovesobelow2", SkiptechAutonomous.Package, SkipdoorUnlimited.Package },
                setting: CompatibilityStatus.FloorSettings?.EnableSkiptech != false,
                failed: Failures.Keys.Any(key => key.StartsWith("Skipdoor Unlimited")));
            Append(report, "Skiptech autonomous", owner + ".skiptech-autonomous", 11,
                new[] { "astryl.asabovesobelow2", SkiptechAutonomous.Package },
                setting: CompatibilityStatus.FloorSettings?.EnableSkiptech != false,
                failed: Failures.Keys.Any(key => key.StartsWith("Skiptech autonomous")));
            if (PipeProjection.OpenAirReady)
                report.AppendLine().Append("Open-air pipes: native world print active.");
            Append(report, "Rimefeller risers", owner + ".rimefeller-risers", 2,
                new[] { "astryl.asabovesobelow2", RimefellerRisers.Package },
                setting: CompatibilityStatus.FloorSettings?.EnableRimefellerRisers != false);
            Append(report, "DBH riser recovery", owner + ".dbh-riser-load", 2,
                new[] { "astryl.asabovesobelow2", DbhRiserLoad.Package },
                setting: CompatibilityStatus.FloorSettings?.EnableDbhRiserRecovery != false);
            Append(report, "Dubs heating risers", owner + ".dch-riser", 2,
                new[] { "astryl.asabovesobelow2", DchRiser.Package }, setting: CompatibilityStatus.DchAtStartup);
            Append(report, "Native transit legs", NativeTransitLegs.Owner, 1, new[] { "astryl.asabovesobelow2" },
                failed: Failures.Keys.Any(key => key.StartsWith("Native transit legs")));
            Append(report, "Native touch perimeter", NativeTouchPerimeter.Owner, 2, new[] { "astryl.asabovesobelow2" },
                failed: Failures.Keys.Any(key => key.StartsWith("Native touch perimeter")));
            Append(report, "Surface visitor exits", SurfaceTravel.ExitOwner, 3, new[] { "astryl.asabovesobelow2" },
                failed: Failures.Keys.Any(key => key.StartsWith(SurfaceTravel.ExitOwner)));
            Append(report, "Planar building shoot source", owner + ".planar-shoot-source", 1,
                new[] { "astryl.asabovesobelow2" }, failed: Failures.ContainsKey("Directed weapon / projected building shoot source"));
            Append(report, "Planar single-shot burst fuel", owner + ".planar-burst-fuel", 1,
                new[] { "astryl.asabovesobelow2" }, failed: Failures.ContainsKey("Directed weapon / single-shot burst fuel"));
            Append(report, "Rimatomics turret aim", NativeTurretAim.Owner, 4,
                new[] { "astryl.asabovesobelow2", NativeTurretAim.Package },
                setting: BandProjectileFlight.Enabled, failed: Failures.Keys.Any(key => key.StartsWith("Rimatomics turret aim")));
            if (ModsConfig.IsActive(CeleTechTurrets.Package))
                report.AppendLine($"CeleTech turrets: registered={CeleTechTurrets.Ready}, enabled={CeleTechTurrets.Enabled}");
            Append(report, "Logical exit candidates", owner + ".logical-exit-geometry", 2, new[] { "astryl.asabovesobelow2" },
                failed: Failures.ContainsKey("Map edges / logical exit candidates"));
            Append(report, "Destructive path segments", owner + ".obstruction-path", 3, new[] { "astryl.asabovesobelow2" },
                failed: Failures.ContainsKey("Obstruction paths / native destructive search"));
            Append(report, "Visitor exit ownership", owner + ".visitor-exit-ownership", 5, new[] { "astryl.asabovesobelow2" },
                failed: Failures.ContainsKey("Visitor exit / native Lord ownership"));
            Append(report, "Routed two-point overlays", owner + ".routed-attached-motes", 3, new[] { "astryl.asabovesobelow2" },
                setting: BandDraw.Enabled, failed: Failures.ContainsKey("Dynamic projection / two-point projectile motes"));
            Append(report, "Routed projectile terminal direction", owner + ".routed-attached-terminal", 1, new[] { "ancot.ancotlibrary" },
                setting: BandDraw.Enabled, failed: Failures.ContainsKey("Dynamic projection / projectile terminal orientation"));
            Append(report, "Projected damage indicators", DamageIndicatorProjection.Owner, 4,
                new[] { "astryl.asabovesobelow2", DamageIndicatorProjection.Package },
                setting: CompatibilityStatus.FloorSettings?.EnableDamageIndicators == true,
                failed: Failures.ContainsKey("Damage Indicators / native text overlay"));
            Append(report, "Dubs Mint Minimap active floor", MinimapBandRefresh.Owner, 1,
                new[] { "astryl.asabovesobelow2", "dubwise.dubsmintminimap" },
                failed: Failures.ContainsKey("Dubs Mint Minimap / active floor refresh"));
            Append(report, "Surface pawn entry", SurfaceTravel.PawnEntryOwner, 1, new[] { "astryl.asabovesobelow2" },
                failed: Failures.Keys.Any(key => key.StartsWith(SurfaceTravel.PawnEntryOwner)));
            Append(report, "Rock generation cleanup", owner + ".rock-generation-cleanup", 1, new[] { "astryl.asabovesobelow2" },
                failed: Failures.ContainsKey("Map generation / rock generation cleanup"));
            Append(report, "Landform rock scatter", owner + ".rock-mineable-guard", 1,
                new[] { "astryl.asabovesobelow2", "m00nl1ght.geologicallandforms", "m00nl1ght.worldtechlevel" },
                failed: Failures.ContainsKey("Map generation / rock mineable result"));
            Append(report, "Surface animal entry", SurfaceTravel.EntryOwner, 1, new[] { "astryl.asabovesobelow2" },
                failed: Failures.Keys.Any(key => key.StartsWith(SurfaceTravel.EntryOwner)));
            Append(report, "Monolyn distributors", MonolynColumns.Owner, 7,
                new[] { "astryl.asabovesobelow2", MonolynColumns.Package },
                failed: Failures.Keys.Any(key => key.StartsWith("Monolyn distributors")));
            Append(report, "Magic Storage risers", MagicStorageRisers.Owner, 6,
                new[] { "astryl.asabovesobelow2", MagicStorageRisers.Package },
                failed: Failures.Keys.Any(key => key.StartsWith("Magic Storage risers")));
            Append(report, "Column pipe protection", owner + ".column-pipes", 5, new[] { "astryl.asabovesobelow2" },
                setting: CompatibilityStatus.FloorSettings?.ProtectColumnPipes != false);
            report.AppendLine().Append("Runtime Compatibility Fixes");
            Append(report, "Missing pawn silhouette", owner + ".silhouettes", 1, new[] { "astryl.asabovesobelow2" },
                setting: CompatibilityStatus.FloorSettings?.GuardMissingSilhouettes != false,
                failed: Failures.Keys.Any(key => key.StartsWith("Missing pawn silhouette")));
            foreach (var entry in Failures)
                report.AppendLine().Append("  PATCH_INSTALL_FAILED ").Append(entry.Key).Append(" � ").Append(entry.Value);
            DiagnosticReports.Write("compatibility", report.ToString());
        }
    }
}

