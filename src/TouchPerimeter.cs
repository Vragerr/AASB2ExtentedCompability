using System;
using System.Collections.Generic;
using Verse;

namespace AASB2ExtendedCompatibility
{
    internal static class TouchPerimeter
    {
        internal static IntVec3[] Offsets(IntVec3 center, CellRect footprint, Predicate<IntVec3> canTouch)
        {
            foreach (var offset in GenAdj.AdjacentCells)
                if (canTouch(center + offset))
                    return GenAdj.AdjacentCells;

            var perimeter = new List<IntVec3>();
            foreach (var cell in footprint.ExpandedBy(1).EdgeCells)
                if (canTouch(cell))
                    perimeter.Add(cell - center);
            return perimeter.Count == 0 ? GenAdj.AdjacentCells : perimeter.ToArray();
        }
    }
}
