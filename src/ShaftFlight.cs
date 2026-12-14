using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility
{
    internal sealed class ShaftFlight
    {
        private readonly MethodInfo solve;
        private readonly FieldInfo opening, distance;

        internal ShaftFlight()
        {
            var shaft = AccessTools.TypeByName("AsAboveSoBelow.ABShaft");
            var solution = shaft?.Assembly.GetType("AsAboveSoBelow.ABShotSolution");
            if (solution?.IsValueType != true)
                throw new TypeLoadException("AASB2 shaft solution");
            solve = AccessTools.DeclaredMethod(shaft, "TrySolve", new[] { typeof(Map), typeof(IntVec3), typeof(IntVec3),
                typeof(float), typeof(float), typeof(bool), solution.MakeByRefType() });
            opening = AccessTools.DeclaredField(solution, "opening");
            distance = AccessTools.DeclaredField(solution, "distance");
            if (solve?.ReturnType != typeof(bool) || !solve.IsStatic || opening?.FieldType != typeof(IntVec3) ||
                distance?.FieldType != typeof(float))
                throw new InvalidOperationException("AASB2 shaft geometry contract changed.");
        }

        internal bool TrySolve(Map map, IntVec3 from, IntVec3 to, float range, out IntVec3 aperture, out float length)
        {
            aperture = IntVec3.Invalid;
            length = 0f;
            if (!float.IsFinite(range) || range < 0 ||
                !BandCompatibility.TryLocate(map, from, out _, out int sourceBand) ||
                !BandCompatibility.TryLocate(map, to, out _, out int targetBand) || sourceBand == targetBand)
                return false;

            var args = new object[] { map, from, to, range, 0f, false, null };
            if (solve.Invoke(null, args) is not true || opening.GetValue(args[6]) is not IntVec3 cell ||
                distance.GetValue(args[6]) is not float value || !float.IsFinite(value) || value < 0f || value > range)
                return false;
            if (!BandCompatibility.TryLocate(map, cell, out _, out int apertureBand) ||
                apertureBand != Math.Max(sourceBand, targetBand))
                return false;
            if (!ClearColumn(map, cell, apertureBand - Math.Min(sourceBand, targetBand)))
                return false;
            aperture = cell;
            length = value;
            return true;
        }

        private static bool ClearColumn(Map map, IntVec3 cell, int levels)
        {
            for (int i = 0; i < levels; i++)
            {
                if (map.terrainGrid.TerrainAt(cell)?.defName != "AB_OpenAir" ||
                    !BandCompatibility.TryAdjacent(map, cell, false, out cell) || map.roofGrid.RoofAt(cell) != null)
                    return false;
            }
            return true;
        }

        internal static Vector3[] Route(Map map, Vector3 start, Vector3 destination, IntVec3 aperture)
        {
            if (!BandCompatibility.TryLocate(map, start.ToIntVec3(), out _, out int from) ||
                !BandCompatibility.TryLocate(map, destination.ToIntVec3(), out _, out int to) || from == to ||
                !BandCompatibility.TryLocate(map, aperture, out _, out int highest) || highest != Math.Max(from, to))
                return null;
            var route = new Vector3[Math.Abs(to - from) + 1];
            for (int offset = 0; offset < route.Length; offset++)
            {
                int index = from < to ? route.Length - 1 - offset : offset;
                route[index] = aperture.ToVector3Shifted();
                if (offset + 1 < route.Length && !BandCompatibility.TryAdjacent(map, aperture, false, out aperture))
                    return null;
            }
            return route;
        }

        internal static Vector3 Position(Vector3 from, Vector3 to, float progress, Vector3[] route)
        {
            if (route == null)
                return Vector3.LerpUnclamped(from, to, progress);
            float departure = HorizontalDistance(from, route[0]);
            float arrival = HorizontalDistance(to, route[route.Length - 1]);
            int ascent = route.Length - 1;
            float offset = Mathf.Clamp01(progress) * (departure + ascent + arrival);
            if (offset < departure)
                return Vector3.LerpUnclamped(from, WithHeight(route[0], from.y), offset / departure);
            offset -= departure;
            if (offset < ascent)
                return WithHeight(route[Mathf.FloorToInt(offset + 0.5f)], Mathf.Lerp(from.y, to.y, progress));
            return Vector3.LerpUnclamped(WithHeight(route[ascent], to.y), to, arrival > 0f ? (offset - ascent) / arrival : 1f);
        }

        private static Vector3 WithHeight(Vector3 cell, float y) => new Vector3(cell.x, y, cell.z);

        private static float HorizontalDistance(Vector3 a, Vector3 b) =>
            Mathf.Sqrt((a.x - b.x) * (a.x - b.x) + (a.z - b.z) * (a.z - b.z));
    }
}
