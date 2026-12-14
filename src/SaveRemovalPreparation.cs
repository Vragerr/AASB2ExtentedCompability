using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AASB2ExtendedCompatibility
{
    internal static class SaveRemovalPreparation
    {
        private const string Package = "vragerr.aasb2extendedcompatibility";
        private const string Owner = CompatibilityStatus.HarmonyId + ".removal";
        private static Game preparedGame;
        private static string preparedSlot;
        private static bool filtering;
        private static bool hooksInstalled;

        internal static void Draw(Listing_Standard listing)
        {
            listing.Label("AASBExt.Removal.Intro".Translate());
            if (Current.Game == null)
                return;
            if (preparedGame == Current.Game && preparedSlot != null)
            {
                listing.Label("AASBExt.Removal.Pending".Translate(preparedSlot));
                if (listing.ButtonText("AASBExt.Removal.Cancel".Translate()))
                    Disarm();
            }
            if (listing.ButtonText("AASBExt.Removal.Analyze".Translate()))
                ShowPlan();
        }

        private sealed class Plan
        {
            internal readonly Dictionary<string, int> Blockers = new();
            internal readonly Dictionary<string, string> Examples = new();
            internal readonly Dictionary<FactoryPortReturns, (Thing Item, int Count)[]> Escrows = new();
            internal readonly List<ThingWithComps> EmptyConstruction = new();
            internal readonly List<Building_VerticalVent> RemovableGrates = new();
            internal readonly List<CompMagicStorageRiser> InactiveLinks = new();
            internal int Cargo;
            internal readonly List<string> TerrainLayers = new();

            internal void Add(string blocker, string example = null)
            {
                Blockers.TryGetValue(blocker, out int count);
                Blockers[blocker] = count + 1;
                if (example != null && !Examples.ContainsKey(blocker))
                    Examples.Add(blocker, example);
            }
        }

        private static void ShowPlan()
        {
            var game = Current.Game;
            var plan = Analyze();
            string report = Explain(plan);
            DiagnosticReports.Write("save-removal-plan", Detail(plan, report));
            if (plan.Cargo != 0 && CanModifyLoadedGame(plan))
            {
                Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                    report + "\n\n" + "AASBExt.Removal.ConfirmCargo".Translate(),
                    () =>
                    {
                        if (Current.Game != game)
                            return;
                        var live = Analyze();
                        if (!CanModifyLoadedGame(live) || live.Escrows.Count != plan.Escrows.Count ||
                            plan.Escrows.Any(entry => !live.Escrows.TryGetValue(entry.Key, out var current) ||
                                !entry.Value.SequenceEqual(current)))
                        {
                            ShowRecheck(live);
                            return;
                        }
                        foreach (var escrow in plan.Escrows.Keys)
                            escrow.Release();
                        ShowUpdatedPlan();
                    }));
            }
            else if (plan.EmptyConstruction.Count > 0 && CanModifyLoadedGame(plan))
            {
                Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                    report + "\n\n" + "AASBExt.Removal.ConfirmBlueprints".Translate(plan.EmptyConstruction.Count),
                    () => CancelConstruction(game, plan.EmptyConstruction)));
            }
            else if (plan.InactiveLinks.Count > 0 && CanModifyLoadedGame(plan))
            {
                Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                    report + "\n\n" + "AASBExt.Removal.ConfirmInactiveLinks".Translate(plan.InactiveLinks.Count),
                    () => ClearInactiveLinks(game, plan.InactiveLinks)));
            }
            else if (plan.RemovableGrates.Count > 0 && CanModifyLoadedGame(plan))
            {
                Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                    report + "\n\n" + "AASBExt.Removal.ConfirmGrates".Translate(plan.RemovableGrates.Count),
                    () => DeconstructGrates(game, plan.RemovableGrates)));
            }
            else if (plan.Blockers.Count == 0)
            {
                string slot = "AASB2-removal-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(
                    report + "\n\n" + "AASBExt.Removal.ConfirmPrepare".Translate(slot),
                    () => Arm(game, slot)));
            }
            else
                Find.WindowStack.Add(new Dialog_MessageBox(report));
        }

        private static void CancelConstruction(Game game, IReadOnlyList<ThingWithComps> approved)
        {
            if (Current.Game != game)
                return;
            var live = Analyze();
            if (!CanModifyLoadedGame(live) || !new HashSet<ThingWithComps>(approved).SetEquals(live.EmptyConstruction))
            {
                ShowRecheck(live);
                return;
            }
            foreach (var construction in approved)
                if (CanCancelConstruction(construction))
                    construction.Destroy(DestroyMode.Cancel);
            ShowUpdatedPlan();
        }

        private static void DeconstructGrates(Game game, IReadOnlyList<Building_VerticalVent> approved)
        {
            if (Current.Game != game)
                return;
            var live = Analyze();
            if (!CanModifyLoadedGame(live) || !new HashSet<Building_VerticalVent>(approved).SetEquals(live.RemovableGrates))
            {
                ShowRecheck(live);
                return;
            }
            foreach (var grate in approved)
                if (CanDeconstructGrate(grate))
                    grate.Destroy(DestroyMode.Deconstruct);
            ShowUpdatedPlan();
        }

        private static void ClearInactiveLinks(Game game, IReadOnlyList<CompMagicStorageRiser> approved)
        {
            if (Current.Game != game)
                return;
            var live = Analyze();
            if (!CanModifyLoadedGame(live) || !new HashSet<CompMagicStorageRiser>(approved).SetEquals(live.InactiveLinks))
            {
                ShowRecheck(live);
                return;
            }
            foreach (var link in approved)
                link.ClearInactiveLink();
            ShowUpdatedPlan();
        }

        private static bool CanModifyLoadedGame(Plan plan) => !plan.Blockers.ContainsKey("Ironman") &&
            !plan.Blockers.ContainsKey("Dependency") && !plan.Blockers.ContainsKey("Job");

        private static void ShowRecheck(Plan plan) =>
            Find.WindowStack.Add(new Dialog_MessageBox(Explain(plan) + "\n" + "AASBExt.Removal.Recheck".Translate()));

        private static void ShowUpdatedPlan()
        {
            var plan = Analyze();
            string report = Explain(plan);
            DiagnosticReports.Write("save-removal-plan", Detail(plan, report));
            Find.WindowStack.Add(new Dialog_MessageBox(report));
        }

        private static Plan Analyze()
        {
            var plan = new Plan();
            if (Current.Game == null || Find.GameInfo.permadeathMode)
                plan.Add("Ironman");
            foreach (var mod in LoadedModManager.RunningModsListForReading)
                if (mod.ModMetaData.Dependencies.Any(dependency => string.Equals(dependency.packageId, Package,
                    StringComparison.OrdinalIgnoreCase)))
                    plan.Add("Dependency", mod.PackageId);

            var visited = new HashSet<Thing>();
            var held = new List<Thing>();
            foreach (var map in Find.Maps)
            {
                foreach (var comp in map.components.Where(Owned))
                {
                    if (!CanOmit(comp))
                        plan.Add("Component", comp.GetType().Name);
                    if (comp is FactoryPortReturns escrow && escrow.GetDirectlyHeldThings() is { Count: > 0 } cargo)
                    {
                        plan.Cargo += cargo.Count;
                        plan.Escrows.Add(escrow, cargo.Select(item => (item, item.stackCount)).ToArray());
                    }
                }
                foreach (var cell in map.AllCells)
                {
                    var top = map.terrainGrid.TopTerrainAt(cell);
                    var under = map.terrainGrid.UnderTerrainAt(cell);
                    var foundation = map.terrainGrid.FoundationAt(cell);
                    if (OwnDef(top) || OwnDef(under) || OwnDef(foundation))
                    {
                        plan.Add("Terrain", Location(map, cell));
                        plan.TerrainLayers.Add(Location(map, cell) + " top=" + top?.defName +
                            " under=" + under?.defName + " foundation=" + foundation?.defName);
                    }
                }
                foreach (var thing in map.listerThings.AllThings)
                {
                    InspectThing(plan, visited, thing);
                    if (thing is IThingHolder holder)
                        ReadHolder(holder, held, plan, visited);
                }
            }

            foreach (var holder in Find.WorldObjects.AllWorldObjects.OfType<IThingHolder>())
                ReadHolder(holder, held, plan, visited);
            foreach (var pawn in Find.WorldPawns.AllPawnsAliveOrDead)
            {
                InspectThing(plan, visited, pawn);
                ReadHolder(pawn, held, plan, visited);
            }
            return plan;
        }

        private static void ReadHolder(IThingHolder holder, List<Thing> held, Plan plan, HashSet<Thing> visited)
        {
            held.Clear();
            ThingOwnerUtility.GetAllThingsRecursively(holder, held);
            foreach (var item in held)
                InspectThing(plan, visited, item);
        }

        private static void InspectThing(Plan plan, HashSet<Thing> visited, Thing thing)
        {
            if (thing == null || !visited.Add(thing))
                return;
            if (thing is ThingWithComps construction && CanCancelConstruction(construction))
            {
                plan.EmptyConstruction.Add(construction);
                plan.Add(construction is Frame ? "Frame" : "Blueprint", Location(thing.Map, thing.Position));
            }
            else if (thing is Building_VerticalVent grate && CanDeconstructGrate(grate))
            {
                plan.RemovableGrates.Add(grate);
                plan.Add("Grate", Location(grate.Map, grate.Position));
            }
            else if (OwnDef(thing.def) || OwnDef(thing.def?.entityDefToBuild) || Owned(thing))
                plan.Add("Thing", thing.def?.defName);
            if (thing is ThingWithComps withComps &&
                withComps.GetComp<CompMagicStorageRiser>() is { LinkEnabled: true } link)
            {
                if (link.CanClearInactiveLink)
                {
                    plan.InactiveLinks.Add(link);
                    plan.Add("InactiveLink", Location(thing.Map, thing.Position));
                }
                else
                    plan.Add("MagicLink", thing.def.defName);
            }
            if (MiliraFlightCompatibility.HasPendingFlight(thing))
                plan.Add("Flight", thing.def.defName);
            if (thing is not Pawn pawn)
                return;
            var job = pawn.CurJob;
            if ((SkiptechAutonomous.Ready && SkiptechAutonomous.OwnsPortalApproach(pawn)) ||
                PsycastCompatibility.PendingJob(job) != null || CrossFloorCastInProgress(pawn) ||
                job != null && (OwnDef(job.def) || OwnTarget(job.targetA) || OwnTarget(job.targetB) ||
                    OwnTarget(job.targetC) || job.targetQueueA?.Any(OwnTarget) == true ||
                    job.targetQueueB?.Any(OwnTarget) == true))
                plan.Add("Job", job?.def?.defName);
        }

        private static bool CanDeconstructGrate(Building_VerticalVent grate) =>
            grate.Spawned && grate.Faction == Faction.OfPlayer && grate.def.defName == "AASBExt_VerticalVent" &&
            grate.def.destroyable && !grate.def.holdsRoof && grate.def.size == IntVec2.One &&
            grate.questTags?.Count is not > 0 && grate.StyleSourcePrecept == null &&
            grate.AllComps is { Count: 1 } comps && comps[0]?.GetType() == typeof(CompFlickable) &&
            !GenConstruct.GetAttachedBuildings(grate).Any();

        private static bool CanCancelConstruction(ThingWithComps construction)
        {
            Type type = construction.GetType();
            if (type != typeof(Blueprint_Build) && (type != typeof(Frame) || !IsEmptyFrame((Frame)construction)))
                return false;
            return construction.Spawned && construction.Faction == Faction.OfPlayer && construction.def.destroyable &&
                construction.def.entityDefToBuild is ThingDef building && building.category == ThingCategory.Building &&
                OwnDef(building) && construction.questTags?.Count is not > 0 && construction.AllComps.Count == 0 &&
                construction.StyleSourcePrecept == null && !GenConstruct.GetAttachedBuildings(construction).Any();
        }

        private static bool IsEmptyFrame(Frame frame) =>
            frame.workDone == 0f && frame.resourceContainer?.Count == 0 &&
            frame.storageGroup == null && frame.storageSettings == null;

        private static bool CrossFloorCastInProgress(Pawn pawn)
        {
            if (!pawn.Spawned || pawn.CurJob?.def?.driverClass is not Type type)
                return false;
            while (type != null && type.FullName != "VEF.Abilities.JobDriver_CastAbilityOnce")
                type = type.BaseType;
            if (type == null)
                return false;
            var compType = type.Assembly.GetType("VEF.Abilities.CompAbilities");
            var comp = pawn.AllComps.FirstOrDefault(candidate => candidate.GetType() == compType);
            if (pawn.CurJob.targetA.IsValid &&
                !BandCompatibility.SameFloor(pawn.Map, pawn.Position, pawn.CurJob.targetA.Cell))
                return true;
            if (comp != null && AccessTools.Field(compType, "currentlyCastingTargets")?.GetValue(comp) is
                RimWorld.Planet.GlobalTargetInfo[] targets)
                return targets.Any(target => target.IsValid && target.Map == pawn.Map &&
                    !BandCompatibility.SameFloor(pawn.Map, pawn.Position, target.Cell));
            return true;
        }

        private static bool OwnTarget(LocalTargetInfo target) => OwnDef(target.Thing?.def) ||
            OwnDef(target.Thing?.def?.entityDefToBuild);

        internal static bool OwnDef(Def def) => def != null &&
            (def.defName?.StartsWith("AASBExt_", StringComparison.Ordinal) == true ||
                string.Equals(def.modContentPack?.PackageId, Package, StringComparison.OrdinalIgnoreCase));

        private static bool Owned(object value) => value.GetType().Assembly == typeof(SaveRemovalPreparation).Assembly;

        internal static bool CanOmit(MapComponent comp) =>
            comp is GlassVisualMap or GlassDrawBuffers or FactoryShafts or VerticalVentExchange ||
            (comp is FactoryPortReturns escrow && escrow.GetDirectlyHeldThings()?.Count == 0);

        private static string Location(Map map, IntVec3 cell) =>
            "map " + map.uniqueID + " " + cell + " level " + BandCompatibility.Level(map, cell);

        private static string Detail(Plan plan, string headline)
        {
            if (plan.TerrainLayers.Count == 0)
                return headline;
            var text = new StringBuilder(headline).AppendLine().AppendLine().Append("Extended terrain layers:");
            foreach (var layer in plan.TerrainLayers.Take(256))
                text.AppendLine().Append(layer);
            if (plan.TerrainLayers.Count > 256)
                text.AppendLine().Append("Remaining cells: ").Append(plan.TerrainLayers.Count - 256);
            return text.ToString();
        }

        private static string Explain(Plan plan)
        {
            var text = new StringBuilder("AASBExt.Removal.Analysis".Translate().ToString());
            foreach (var entry in plan.Blockers)
            {
                plan.Examples.TryGetValue(entry.Key, out var example);
                text.AppendLine().Append(("AASBExt.Removal.Block." + entry.Key).Translate(entry.Value))
                    .Append(example == null ? "" : " (" + example + ")");
            }
            if (plan.Cargo > 0)
                text.AppendLine().Append("AASBExt.Removal.Cargo".Translate(plan.Cargo));
            if (plan.Blockers.Count == 0 && plan.Cargo == 0)
                text.AppendLine().Append("AASBExt.Removal.Clear".Translate());
            return text.ToString();
        }

        private static void Arm(Game game, string slot)
        {
            if (Current.Game != game)
                return;
            var plan = Analyze();
            if (plan.Blockers.Count != 0 || plan.Cargo != 0 || File.Exists(GenFilePaths.FilePathForSavedGame(slot)))
            {
                Find.WindowStack.Add(new Dialog_MessageBox(Explain(plan) + "\n" + "AASBExt.Removal.Recheck".Translate()));
                return;
            }
            if (!InstallSaveHooks())
                return;
            preparedGame = game;
            preparedSlot = slot;
            Find.WindowStack.Add(new Dialog_MessageBox("AASBExt.Removal.Pending".Translate(slot)));
        }

        private static void Disarm()
        {
            preparedGame = null;
            preparedSlot = null;
        }

        private static bool InstallSaveHooks()
        {
            if (hooksInstalled)
                return true;
            var harmony = new Harmony(Owner);
            try
            {
                var save = AccessTools.DeclaredMethod(typeof(GameDataSaveLoader), nameof(GameDataSaveLoader.SaveGame),
                    new[] { typeof(string) });
                var components = AccessTools.DeclaredMethod(typeof(Map), "ExposeComponents", Type.EmptyTypes);
                if (save?.ReturnType != typeof(void) || components?.ReturnType != typeof(void) ||
                    Harmony.GetPatchInfo(components)?.Owners.Any() == true)
                    throw new InvalidOperationException("The map component serializer is different or has a competing patch.");
                Apply(harmony, save, nameof(BeginSave), nameof(EndSave));
                Apply(harmony, components, nameof(FilterComponents), nameof(RestoreComponents));
                hooksInstalled = true;
                return true;
            }
            catch (Exception error)
            {
                harmony.UnpatchAll(Owner);
                Find.WindowStack.Add(new Dialog_MessageBox("AASBExt.Removal.Contract".Translate(error.GetBaseException().Message)));
                return false;
            }
        }

        private static void Apply(Harmony harmony, MethodInfo method, string prefix, string finalizer)
        {
            var type = typeof(SaveRemovalPreparation);
            harmony.Patch(method, prefix: new HarmonyMethod(type, prefix), finalizer: new HarmonyMethod(type, finalizer));
            if (!IntegrationStatus.Registered(method, Owner))
                throw new InvalidOperationException("Could not register the prepared save handler.");
        }

        private static bool BeginSave(string __0, out bool __state)
        {
            __state = false;
            if (preparedSlot == null || Current.Game != preparedGame ||
                !string.Equals(__0, preparedSlot, StringComparison.OrdinalIgnoreCase))
                return true;
            var plan = Analyze();
            if (File.Exists(GenFilePaths.FilePathForSavedGame(__0)) || plan.Blockers.Count != 0 || plan.Cargo != 0)
            {
                Disarm();
                DiagnosticReports.Write("save-removal-plan", Explain(plan));
                Messages.Message("AASBExt.Removal.Recheck".Translate(), MessageTypeDefOf.RejectInput);
                return false;
            }
            __state = filtering = true;
            return true;
        }

        private static void EndSave(string __0, bool __state)
        {
            if (!__state)
                return;
            filtering = false;
            Disarm();
            bool written = File.Exists(GenFilePaths.FilePathForSavedGame(__0));
            Messages.Message((written ? "AASBExt.Removal.Written" : "AASBExt.Removal.SaveFailed").Translate(__0),
                written ? MessageTypeDefOf.NeutralEvent : MessageTypeDefOf.RejectInput);
        }

        private static void FilterComponents(Map __instance, out List<MapComponent> __state)
        {
            __state = null;
            if (!filtering || Scribe.mode != LoadSaveMode.Saving)
                return;
            __state = __instance.components;
            __instance.components = __state.Where(comp => !CanOmit(comp)).ToList();
        }

        private static void RestoreComponents(Map __instance, List<MapComponent> __state)
        {
            if (__state != null)
                __instance.components = __state;
        }
    }
}
