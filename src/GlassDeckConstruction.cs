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
            if (!GlassDeckConstruction.HasSupport(map, loc))
                return new AcceptanceReport("AASBExt.Floor.RequiresRoof".Translate());
            return true;
        }
    }

    [StaticConstructorOnStartup]
    internal static class GlassDeckConstruction
    {
        private const string Deck = "AASBExt_ExperimentalGlassFloor";
        private const string Roof = "AB_RoofSurface";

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
            }
            catch (System.Exception error)
            {
                IntegrationStatus.NoteFailure("Glass deck", "frame completion", error);
            }
        }

        internal static bool HasSupport(Map map, IntVec3 cell)
        {
            if (!BandCompatibility.IsBanded(map) || !cell.InBounds(map) ||
                !BandCompatibility.TryAdjacent(map, cell, false, out var lower) ||
                !lower.InBounds(map) || map.roofGrid.RoofAt(lower)?.isNatural != false)
                return false;
            var grid = map.terrainGrid;
            return grid.BaseTerrainAt(cell)?.defName == Roof;
        }

        private static bool CheckBeforeCompletion(Frame __instance)
        {
            if (__instance.def.entityDefToBuild is not TerrainDef terrain || terrain.defName != Deck ||
                HasSupport(__instance.Map, __instance.Position))
                return true;

            // Use the ordinary cancellation path before CompleteConstruction consumes materials.
            Messages.Message("AASBExt.Floor.RequiresRoof".Translate(), __instance, MessageTypeDefOf.RejectInput, false);
            __instance.Destroy(DestroyMode.Cancel);
            return false;
        }
    }
}
