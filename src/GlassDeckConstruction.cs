using HarmonyLib;
using RimWorld;
using Verse;

namespace AASB2ExtendedCompatibility
{
    public sealed class PlaceWorker_ExperimentalGlassFloor : PlaceWorker
    {
        public override AcceptanceReport AllowsPlacing(BuildableDef checkingDef, IntVec3 loc, Rot4 rot, Map map,
            Thing thingToIgnore = null, Thing thing = null)
        {
            if (CompatibilityStatus.FloorSettings?.EnablePlacement != true)
                return new AcceptanceReport("AASBExt.Floor.Disabled".Translate());
            var error = GlassDeckConstruction.Rejection(map, loc, placement: true, out _);
            return error == null ? (AcceptanceReport)true : new AcceptanceReport(error.Translate());
        }
    }

    [StaticConstructorOnStartup]
    internal static class GlassDeckConstruction
    {
        private const string Deck = "AASBExt_ExperimentalGlassFloor";
        private const string Roof = "AB_RoofSurface";
        internal static bool Ready { get; }

        static GlassDeckConstruction()
        {
            if (DefDatabase<TerrainDef>.GetNamedSilentFail(Deck) == null)
                return;
            const string owner = CompatibilityStatus.HarmonyId + ".glass-construction";
            var harmony = new Harmony(owner);
            try
            {
                var method = AccessTools.DeclaredMethod(typeof(Frame), nameof(Frame.CompleteConstruction), new[] { typeof(Pawn) });
                if (method?.ReturnType != typeof(void))
                    throw new System.MissingMethodException(typeof(Frame).FullName, nameof(Frame.CompleteConstruction));
                harmony.Patch(method, prefix: new HarmonyMethod(typeof(GlassDeckConstruction), nameof(CheckBeforeCompletion)));
                Ready = IntegrationStatus.Registered(method, owner);
                if (!Ready)
                    throw new System.InvalidOperationException("Glass frame guard did not register.");
            }
            catch (System.Exception error)
            {
                harmony.UnpatchAll(owner);
                IntegrationStatus.NoteFailure("Glass deck", "frame completion", error);
            }
        }

        internal static string Rejection(Map map, IntVec3 cell, bool placement, out IntVec3 lower)
        {
            lower = IntVec3.Invalid;
            if (!BandCompatibility.IsBanded(map) || !cell.InBounds(map) ||
                !BandCompatibility.TryAdjacent(map, cell, false, out lower) || !lower.InBounds(map))
                return "AASBExt.Mountain.NoPair";
            var roof = map.roofGrid.RoofAt(lower);
            if (MountainFloor.IsMountainPair(map, cell, roof))
                return !Ready ? "AASBExt.Mountain.Unavailable" :
                    placement && CompatibilityStatus.FloorSettings?.EnableMountainGlass == false
                        ? "AASBExt.Mountain.GlassDisabled" : MountainFloor.Rejection(map, cell, lower);
            return roof != null && map.terrainGrid.BaseTerrainAt(cell)?.defName == Roof
                ? null : "AASBExt.Floor.RequiresRoof";
        }

        private static bool CheckBeforeCompletion(Frame __instance)
        {
            if (__instance.def.entityDefToBuild is not TerrainDef terrain || terrain.defName != Deck)
                return true;
            var error = Rejection(__instance.Map, __instance.Position, placement: false, out _);
            if (error == null)
                return true;

            // Use the ordinary cancellation path before CompleteConstruction consumes materials.
            Messages.Message(error.Translate(), __instance, MessageTypeDefOf.RejectInput, false);
            __instance.Destroy(DestroyMode.Cancel);
            return false;
        }
    }
}
