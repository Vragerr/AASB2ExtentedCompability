using System;
using RimWorld;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility
{
    public sealed class SectionLayer_ProjectedGas : SectionLayer_Gas
    {
        internal static bool DirtyHookReady;
        [ThreadStatic] private static bool sendingDirty;
        private IntVec3 sample;

        private static ulong Changes => MapMeshFlagDefOf.Gas | MapMeshFlagDefOf.Terrain |
            MapMeshFlagDefOf.Buildings | MapMeshFlagDefOf.FogOfWar | MapMeshFlagDefOf.Roofs;

        public SectionLayer_ProjectedGas(Section section) : base(section) => relevantChangeTypes = Changes;

        private static bool Enabled => DirtyHookReady && CompatibilityStatus.FloorSettings?.EnableVisual == true;
        public override bool Visible => Enabled && base.Visible;
        public override Color ColorAt(IntVec3 cell) => base.DensityAt(sample);

        public override void Regenerate()
        {
            ClearSubMeshes(MeshParts.All);
            var map = Map;
            if (!Enabled || !BandCompatibility.IsBanded(map) || BandCompatibility.ResolveNativeBelow(map) is not { } resolve)
                return;
            var mesh = GetSubMesh(Mat);
            float altitude = AltitudeLayer.Gas.AltitudeFor() - 0.021f;
            foreach (var cell in section.CellRect)
            {
                if (map.fogGrid.IsFogged(cell))
                    continue;
                sample = resolve(cell);
                if (sample == cell && GlassVisualMap.TryLowerIndex(map, map.cellIndices.CellToIndex(cell),
                    out int lower, view: true))
                    sample = map.cellIndices.IndexToCell(lower);
                if (sample == cell || !map.gasGrid.AnyGasAt(sample))
                    continue;
                int first = mesh.verts.Count;
                AddCell(cell, map.cellIndices.CellToIndex(sample), first, mesh, altitude);
                ClipQuad(mesh, cell, first);
            }
            if (mesh.verts.Count != 0)
                mesh.FinalizeMesh(MeshParts.All);
        }

        private static void ClipQuad(LayerSubMesh mesh, IntVec3 cell, int first)
        {
            var min = mesh.verts[first];
            var max = mesh.verts[first + 2];
            for (int i = first; i < first + 4; i++)
            {
                var vertex = mesh.verts[i];
                vertex.x = Mathf.Clamp(vertex.x, cell.x, cell.x + 1);
                vertex.z = Mathf.Clamp(vertex.z, cell.z, cell.z + 1);
                mesh.verts[i] = vertex;
                var uv = mesh.uvs[i];
                uv.x = Mathf.InverseLerp(min.x, max.x, vertex.x);
                uv.y = Mathf.InverseLerp(min.z, max.z, vertex.z);
                mesh.uvs[i] = uv;
            }
        }

        internal static void InvalidateAbove(Map map, IntVec3 cell, ulong flags)
        {
            if (sendingDirty || !Enabled || (flags & Changes) == 0 ||
                !BandCompatibility.TryLocate(map, cell, out _, out int floor))
                return;
            sendingDirty = true;
            try
            {
                while (BandCompatibility.TryAdjacent(map, cell, upward: true, out var above) &&
                    BandCompatibility.TryLocate(map, above, out _, out int next) && next > floor)
                {
                    map.mapDrawer.MapMeshDirty(above, MapMeshFlagDefOf.Gas, false, false);
                    cell = above;
                    floor = next;
                }
            }
            finally { sendingDirty = false; }
        }
    }
}
