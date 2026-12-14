using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using AsAboveSoBelow;
using HarmonyLib;
using Verse;

namespace AASB2ExtendedCompatibility;

// VFESecurity already owns the attachment, area effect and timer. Its native
// range check is the consumer of the packed map distance.
internal static class BandSearchlight
{
    internal const string Package = "vanillaexpanded.vfesecurity";
    internal static bool Ready { get; private set; }

    internal static void Install()
    {
        if (!ModsConfig.IsActive(Package))
            return;
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".searchlight");
        try
        {
            var type = AccessTools.TypeByName("VFESecurity.MoteSpotLight");
            var tick = AccessTools.DeclaredMethod(type, "Tick", Type.EmptyTypes);
            var range = AccessTools.DeclaredField(type, "maxDistanceSquared");
            NativePatchContract.Require(tick, typeof(MoteAttached).IsAssignableFrom(type) && range?.FieldType == typeof(float),
                "Searchlight attachment and native range");
            maxDistance = AccessTools.FieldRefAccess<MoteAttached, float>(range);
            harmony.Patch(tick, transpiler: new HarmonyMethod(typeof(BandSearchlight), nameof(UsePhysicalRange)));
            var dazzle = AccessTools.TypeByName("VFESecurity.Verb_Dazzle");
            var canHit = AccessTools.DeclaredMethod(dazzle, nameof(Verb.CanHitTarget), new[] { typeof(LocalTargetInfo) });
            NativePatchContract.RequireCalls(canHit, NativeSight, 1, "Searchlight pre-cast sight");
            harmony.Patch(canHit, transpiler: new HarmonyMethod(typeof(BandSearchlight), nameof(UsePhysicalSight)));
            Ready = true;
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Searchlight", "native attached range", error);
        }
    }

    private static AccessTools.FieldRef<MoteAttached, float> maxDistance;

    private static IEnumerable<CodeInstruction> UsePhysicalRange(IEnumerable<CodeInstruction> body) =>
        NativePatchContract.ReplaceCall(body, typeof(BandSearchlight),
            AccessTools.DeclaredMethod(typeof(IntVec3Utility), nameof(IntVec3Utility.DistanceToSquared),
                new[] { typeof(IntVec3), typeof(IntVec3) }), nameof(DistanceSquared), new CodeInstruction(OpCodes.Ldarg_0));

    private static System.Reflection.MethodInfo NativeSight => AccessTools.DeclaredMethod(typeof(GenSight),
        nameof(GenSight.LineOfSight), new[] { typeof(IntVec3), typeof(IntVec3), typeof(Map) });

    private static IEnumerable<CodeInstruction> UsePhysicalSight(IEnumerable<CodeInstruction> body) =>
        NativePatchContract.ReplaceCall(body, typeof(BandSearchlight), NativeSight,
            nameof(HasPhysicalSight), new CodeInstruction(OpCodes.Ldarg_0));

    private static bool HasPhysicalSight(IntVec3 source, IntVec3 target, Map map, Verb verb)
    {
        if (CompatibilityStatus.FloorSettings?.EnableSearchlight != true || !ABCombatV2.Enabled ||
            ABBands.CompOf(map) is not { Banded: true } bands || !source.InBounds(map) || !target.InBounds(map) ||
            bands.BandOf(source) == bands.BandOf(target))
            return GenSight.LineOfSight(source, target, map);

        return ABShaft.TrySolve(map, source, target, verb.EffectiveRange, verb.verbProps.minRange, false, out _);
    }

    private static float DistanceSquared(IntVec3 source, IntVec3 position, MoteAttached mote)
    {
        // The native consumer converts the result to float immediately afterwards.
        if (CompatibilityStatus.FloorSettings?.EnableSearchlight != true || !ABCombatV2.Enabled ||
            mote.Map is not { } map || mote.link1.Target.Thing is not { Spawned: true } target || target.Map != map ||
            ABBands.CompOf(map) is not { Banded: true } bands ||
            !source.InBounds(map) || !target.Position.InBounds(map) ||
            bands.BandOf(source) == bands.BandOf(target.Position))
            return source.DistanceToSquared(position);

        float limit = maxDistance(mote);
        if (!ABShaft.TrySolve(map, source, target.Position, UnityEngine.Mathf.Sqrt(limit), 0f, false, out var route))
            return float.PositiveInfinity;
        return route.distance * route.distance;
    }
}
