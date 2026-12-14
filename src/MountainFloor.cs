using RimWorld;
using Verse;

namespace AASB2ExtendedCompatibility
{
    internal static class MountainFloor
    {
        internal static bool IsMountainPair(Map map, IntVec3 upper, RoofDef lowerRoof) =>
            lowerRoof?.isNatural == true || lowerRoof != null && lowerRoof == RoofDefOf.RoofConstructed &&
                map.terrainGrid.BaseTerrainAt(upper)?.defName == "AB_MountainTop";

        internal static bool HasEnclosedSurface(Map map, IntVec3 upper) =>
            map.roofGrid.RoofAt(upper) != null && HasSolidFloor(map, upper);

        internal static string Rejection(Map map, IntVec3 upper, IntVec3 lower)
        {
            if (map.roofGrid.RoofAt(upper) == null)
                return "AASBExt.Mountain.UpperRoof";
            if (!HasSolidFloor(map, upper) || !HasSolidFloor(map, lower))
                return "AASBExt.Mountain.Support";
            return IsClear(map, upper, lower) ? null : "AASBExt.Mountain.Blocked";
        }

        internal static bool IsClear(Map map, IntVec3 upper, IntVec3 lower) =>
            map.edificeGrid[lower]?.def.Fillage != FillCategory.Full &&
            map.edificeGrid[upper]?.def.Fillage != FillCategory.Full;

        private static bool HasSolidFloor(Map map, IntVec3 cell)
        {
            var grid = map.terrainGrid;
            return grid.TerrainAt(cell)?.passability == Traversability.Standable &&
                grid.BaseTerrainAt(cell) is TerrainDef support && support.passability == Traversability.Standable &&
                support.affordances?.Contains(TerrainAffordanceDefOf.Heavy) == true;
        }
    }
}
