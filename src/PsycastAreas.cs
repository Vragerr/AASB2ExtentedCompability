using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using VEF.Abilities;
using VEF.Weapons;
using Verse;
using Ability = VEF.Abilities.Ability;

namespace AASB2ExtendedCompatibility;

internal static class PsycastAreas
{
    private static readonly Type ThisType = typeof(PsycastAreas);
    private static readonly ConditionalWeakTable<Projectile, object> relayed = new();
    private static readonly MethodInfo Radial = AccessTools.DeclaredMethod(typeof(GenRadial),
        nameof(GenRadial.RadialDistinctThingsAround), new[] { typeof(IntVec3), typeof(Map), typeof(float), typeof(bool) });
    private static readonly MethodInfo Start = AccessTools.DeclaredMethod(typeof(DamageWorker),
        nameof(DamageWorker.ExplosionStart), new[] { typeof(Explosion), typeof(List<IntVec3>) });
    private record CastArea(Pawn Caster, GlobalTargetInfo[] Targets, bool Blast);
    [ThreadStatic] private static CastArea castArea;
    [ThreadStatic] private static Projectile impact;
    internal static bool ImpactReady;
    private static bool chainReady, pulseReady, emitterReady;
    private static Type periodic;

    private static HarmonyMethod Hook(string name) => PsycastMethods.Hook(ThisType, name);
    private static MethodInfo Method(Type type, string name, params Type[] args) => AccessTools.DeclaredMethod(type, name, args.Length == 0 ? null : args);

    private static void Patch(Harmony harmony, Type type, string name, string transpiler) =>
        harmony.Patch(Method(type, name), transpiler: Hook(transpiler));

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(Method(typeof(Ability), "GetTargetsAround", typeof(IntVec3), typeof(TargetingParameters), typeof(bool)),
            postfix: Hook(nameof(VefTargets)));
        harmony.Patch(Method(typeof(RimWorld.Ability), nameof(RimWorld.Ability.GetAffectedTargets), typeof(LocalTargetInfo)),
            postfix: Hook(nameof(RoyaltyTargets)));
        emitterReady = PsycastMethods.Feature("orbital surface cells", patches =>
            Patch(patches, typeof(PowerBeam), "StartRandomFireAndDoFlameDamage", nameof(RestrictEmitter)));
        var place = Method(typeof(GenPlace), nameof(GenPlace.TryPlaceThing), typeof(Thing), typeof(IntVec3), typeof(Map),
            typeof(ThingPlaceMode), typeof(Thing).MakeByRefType(), typeof(Action<Thing, int>), typeof(Predicate<IntVec3>), typeof(Rot4?), typeof(int));
        if (place != null)
            harmony.Patch(place, prefix: Hook(nameof(RestrictPlacement)));
    }

    private static void VefTargets(Ability __instance, IntVec3 __0, ref IEnumerable<GlobalTargetInfo> __result)
    {
        var map = __instance.pawn?.Map;
        var bands = ABBands.CompOf(map);
        if (bands?.Banded == true && !bands.InGutter(__0))
            __result = __result.Where(target => target.Map == map && PsycastMethods.SameFloor(bands, __0, target.Cell));
    }

    private static void RoyaltyTargets(RimWorld.Ability __instance, LocalTargetInfo __0, ref IEnumerable<LocalTargetInfo> __result)
    {
        var bands = ABBands.CompOf(__instance.pawn?.Map);
        if (__instance is Psycast && __instance.def.HasAreaOfEffect && __instance.def.canUseAoeToGetTargets &&
            bands?.Banded == true && !bands.InGutter(__0.Cell))
            __result = __result.Where(target => PsycastMethods.SameFloor(bands, __0.Cell, target.Cell));
    }

    internal static bool CheckArea(Ability ability, ABBandMap bands, IntVec3 cell)
    {
        if (ability.def.hasAoE && !PsycastMethods.Areas ||
            ability.def.GetModExtension<AbilityExtension_Explosion>() is { onCaster: false } effect &&
            (!PsycastMethods.Areas || !ImpactReady))
            return false;

        var placement = ability is Ability_SpawnBuilding && UsesNativeCast(ability, typeof(Ability_SpawnBuilding))
            ? ability.def.GetModExtension<AbilityExtension_Building>()?.building
            : ability is Ability_Spawn && UsesNativeCast(ability, typeof(Ability_Spawn))
                ? ability.def.GetModExtension<AbilityExtension_Spawn>()?.thing : null;
        return placement == null || GenAdj.OccupiedRect(cell, Rot4.North, placement.size).All(part =>
            PsycastMethods.SameFloor(bands, cell, part) && part.InBounds(ability.pawn.Map) && !bands.InGutter(part));
    }

    private static bool UsesNativeCast(Ability ability, Type worker) =>
        AccessTools.Method(ability.GetType(), nameof(Ability.Cast), new[] { typeof(GlobalTargetInfo[]) })?.DeclaringType == worker;

    internal static void Cast(Ability ability, GlobalTargetInfo[] targets)
    {
        var previous = castArea;
        bool blast = PsycastMethods.Areas && ImpactReady &&
            ability.def.GetModExtension<AbilityExtension_Explosion>() is { onCaster: false };
        castArea = new CastArea(ability.pawn, targets, blast);
        try { ability.Cast(targets); }
        finally { castArea = previous; }
    }

    private static void RestrictPlacement(IntVec3 __1, Map __2, ref Predicate<IntVec3> __6)
    {
        if (castArea is not { } area || area.Caster.Map != __2 || ABBands.CompOf(__2) is not { Banded: true } bands ||
            !area.Targets.Any(target => target.Map == __2 && target.Cell == __1))
            return;
        var previous = __6;
        __6 = cell => PsycastMethods.SameFloor(bands, __1, cell) && (previous?.Invoke(cell) ?? true);
    }

    private static IEnumerable<CodeInstruction> RestrictEmitter(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, ThisType, Method(typeof(GenRadial), nameof(GenRadial.RadialCellsAround),
            typeof(IntVec3), typeof(float), typeof(bool)), nameof(EmitterCells), new CodeInstruction(OpCodes.Ldarg_0));

    private static IEnumerable<IntVec3> EmitterCells(IntVec3 center, float radius, bool includeCenter, PowerBeam beam)
    {
        var cells = GenRadial.RadialCellsAround(center, radius, includeCenter);
        var bands = ABBands.CompOf(beam.Map);
        return bands?.Banded == true ? cells.Where(cell => PsycastMethods.SameFloor(bands, center, cell)) : cells;
    }

    private static bool blastInstalled, psycastBlast;
    private static Type teslaProjectile;
    internal static void EnsureBlastCells()
    {
        if (blastInstalled)
            return;
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".blast-cells");
        harmony.Patch(AccessTools.DeclaredMethod(typeof(Explosion), nameof(Explosion.StartExplosion)),
            transpiler: Hook(nameof(RestrictBlast)));
        blastInstalled = true;
    }

    internal static void InstallBlastCells(Harmony harmony)
    {
        EnsureBlastCells();
        ImpactScope(harmony, Method(typeof(Projectile_Explosive), "Explode"));
        ImpactScope(harmony, Method(typeof(AbilityProjectile), "DoExplosion", typeof(Map), typeof(float)));
        teslaProjectile = typeof(TeslaProjectile);
        psycastBlast = true;
    }

    internal static void InstallContinuations(bool vpe)
    {
        chainReady = PsycastMethods.Feature("chain", harmony =>
        {
            Patch(harmony, typeof(TeslaProjectile), "NextTarget", nameof(RestrictRadial));
            harmony.Patch(Method(typeof(TeslaProjectile), "FireAt"), postfix: Hook(nameof(MarkBounce)));
            ImpactScope(harmony, Method(typeof(TeslaProjectile), "Impact", typeof(Thing), typeof(bool)));
        });
        PsycastMethods.Feature("chain endpoints", harmony => Patch(harmony, typeof(TeslaProjectile), "DrawAt", nameof(ChainOrigin)));
        if (!vpe)
            return;
        pulseReady = PsycastMethods.Feature("pulse", harmony =>
        {
            var worker = periodic = AccessTools.TypeByName("VanillaPsycastsExpanded.Staticlord.BallLightning");
            Patch(harmony, worker, "Tick", nameof(RestrictRadial));
            ImpactScope(harmony, Method(worker, "Impact", typeof(Thing), typeof(bool)));
        });
        PsycastMethods.Feature("pulse endpoints", harmony => Patch(harmony, periodic, "DrawAt", nameof(PulseEndpoints)));
    }

    private static readonly Type sustainedLine = AccessTools.TypeByName("VanillaPsycastsExpanded.Projectile_FrostRay");
    internal static bool IsSustained(Type type) => sustainedLine?.IsAssignableFrom(type) == true;

    internal static bool ContinuedSafely(Type type) => type != null && !IsSustained(type) &&
        (!typeof(TeslaProjectile).IsAssignableFrom(type) || chainReady && ImpactReady) &&
        (type != periodic || pulseReady && ImpactReady);

    internal static bool CheckOrbital(ThingDef payload, ABBandMap bands, IntVec3 center)
    {
        if (!PsycastMethods.Areas || payload?.thingClass is not Type type || !typeof(PowerBeam).IsAssignableFrom(type) ||
            AccessTools.Method(type, "Tick", Type.EmptyTypes)?.DeclaringType != typeof(PowerBeam))
            return false;
        if (emitterReady)
            return !bands.InGutter(center);
        var floor = bands.RectOfBand(bands.BandOf(center));
        return center.z - PowerBeam.Radius >= floor.minZ && center.z + PowerBeam.Radius <= floor.maxZ;
    }

    private static void ImpactScope(Harmony harmony, MethodInfo body) =>
        harmony.Patch(body, prefix: Hook(nameof(BeginImpact)), finalizer: Hook(nameof(EndImpact)));

    private static void BeginImpact(Projectile __instance, out Projectile __state)
    {
        __state = impact;
        impact = (Marked(__instance) || BandProjectileFlight.Carries(__instance)) ? __instance : null;
    }

    private static void EndImpact(Projectile __state) => impact = __state;

    private static IEnumerable<CodeInstruction> RestrictBlast(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, ThisType, Start, nameof(OnBlast));

    private static void OnBlast(DamageWorker worker, Explosion explosion, List<IntVec3> cells)
    {
        CeleTechLaser.RestrictExplosion(explosion, cells);
        if (!psycastBlast)
        {
            worker.ExplosionStart(explosion, cells);
            return;
        }
        var map = explosion.Map;
        var center = explosion.Position;
        var bands = ABBands.CompOf(map);
        var source = impact ?? BandProjectileFlight.CurrentImpact;
        if (bands?.Banded == true && (source != null && explosion.instigator == source.Launcher &&
            (explosion.projectile == source.def || explosion.projectile == null &&
                (teslaProjectile.IsInstanceOfType(source) || source.PositionHeld == center)) ||
            castArea is { Blast: true } area && explosion.instigator == area.Caster &&
            area.Targets.Any(target => target.Map == map && target.Cell == center)))
            cells.RemoveAll(cell => !PsycastMethods.SameFloor(bands, center, cell));
        worker.ExplosionStart(explosion, cells);
    }

    private static IEnumerable<CodeInstruction> RestrictRadial(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, ThisType, Radial, nameof(ProjectileTargets), new CodeInstruction(OpCodes.Ldarg_0));

    private static IEnumerable<Thing> ProjectileTargets(IntVec3 center, Map map, float radius, bool useCenter, Projectile shot)
    {
        if (!Marked(shot))
            return GenRadial.RadialDistinctThingsAround(center, map, radius, useCenter);
        center = BandProjectileFlight.PhysicalCell(shot, center);
        var native = GenRadial.RadialDistinctThingsAround(center, map, radius, useCenter);
        var bands = ABBands.CompOf(map);
        return bands?.Banded == true ?
            native.Where(thing => thing.MapHeld == map && PsycastMethods.SameFloor(bands, center, thing.PositionHeld)) : native;
    }

    private static IEnumerable<CodeInstruction> ChainOrigin(IEnumerable<CodeInstruction> instructions)
    {
        var drawPos = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawPos));
        return NativePatchContract.ReplaceCall(NativePatchContract.ReplaceCall(instructions, ThisType, drawPos,
            nameof(DrawnPosition), new CodeInstruction(OpCodes.Ldarg_1)), ThisType,
            Method(typeof(GenThing), nameof(GenThing.TrueCenter), typeof(Thing)),
            nameof(ChainDrawStart), new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1));
    }

    private static Vector3 DrawnPosition(Thing thing, Vector3 drawn) => BandDraw.Endpoint(thing, drawn, thing.DrawPos);

    private static Vector3 ChainDrawStart(Thing holder, Projectile shot, Vector3 drawn)
    {
        var bands = Marked(shot) ? ABBands.CompOf(shot.Map) : null;
        var start = bands?.Banded == true && !PsycastMethods.SameFloor(bands, shot.Position, holder.PositionHeld)
            ? BandProjectileFlight.ReceivingOrigin(shot) : holder.TrueCenter();
        return BandDraw.Endpoint(shot, drawn, start);
    }

    private static void MarkBounce(TeslaProjectile __instance, List<TeslaProjectile> ___allProjectiles, Thing target)
    {
        if (Marked(__instance) && ___allProjectiles.LastOrDefault() is { } child && child.intendedTarget.Thing == target)
            Mark(child);
    }

    private static IEnumerable<CodeInstruction> PulseEndpoints(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, ThisType, AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawPos)), nameof(PulseEndpoint),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1));

    private static Vector3 PulseEndpoint(Thing target, Projectile shot, Vector3 drawn) =>
        target?.MapHeld != shot.Map || !BandCompatibility.SameFloor(shot.Map, shot.Position, target.PositionHeld)
            ? drawn : BandDraw.Endpoint(shot, drawn, target.DrawPos);

    internal static void InstallAura(Harmony harmony) =>
        Patch(harmony, AccessTools.TypeByName("VPE_Luminis.HediffComp_RadiantBeacon"),
            nameof(HediffComp.CompPostTick), nameof(ExpandAura));

    internal static void InstallLinks(Harmony harmony)
    {
        var link = AccessTools.TypeByName("VanillaPsycastsExpanded.Hediff_GroupLink");
        Patch(harmony, link, "LinkAllPawnsAround", nameof(ExpandAura));
        Patch(harmony, link, "Tick", nameof(KeepLinks));
        Patch(harmony, link, "Draw", nameof(DrawLinks));
        Patch(harmony, AccessTools.TypeByName("VanillaPsycastsExpanded.Ability_WordOf"), "Cast", nameof(WordLinks));
    }

    private static IEnumerable<CodeInstruction> ExpandAura(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, ThisType, Radial, nameof(AuraTargets));

    private static IEnumerable<Thing> AuraTargets(IntVec3 center, Map map, float radius, bool useCenter)
    {
        var bands = ABBands.CompOf(map);
        if (bands?.Banded != true || bands.InGutter(center) || !(radius > 0f && radius <= GenRadial.MaxRadialPatternRadius))
            return GenRadial.RadialDistinctThingsAround(center, map, radius, useCenter);

        int source = bands.BandOf(center);
        return Enumerable.Range(0, bands.bandCount).Where(floor => floor == source || bands.IsOpen(floor))
            .SelectMany(floor =>
            {
                var projected = bands.Translate(center, floor);
                return GenRadial.RadialDistinctThingsAround(projected, map, radius, floor != source || useCenter)
                    .Where(target => PsycastMethods.SameFloor(bands, projected, target.PositionHeld) &&
                        (floor == source || target is Pawn { Dead: false, Spawned: true } &&
                         float.IsFinite(LinkDistance(target.Position, center, map))));
            });
    }

    private static float LinkDistance(IntVec3 target, IntVec3 origin, Map map)
    {
        var bands = ABBands.CompOf(map);
        if (bands?.Banded != true || PsycastMethods.SameFloor(bands, origin, target))
            return target.DistanceTo(origin);
        return !target.Fogged(map) && PsycastLaunch.OpenRoute(map, bands, origin, target, float.MaxValue, out _)
            ? bands.Translate(target, bands.BandOf(origin)).DistanceTo(origin) : float.PositiveInfinity;
    }

    private static IEnumerable<CodeInstruction> KeepLinks(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, ThisType, Method(typeof(IntVec3Utility), nameof(IntVec3Utility.DistanceTo), typeof(IntVec3), typeof(IntVec3)),
            nameof(LinkedDistance), new CodeInstruction(OpCodes.Ldarg_0));

    private static float LinkedDistance(IntVec3 target, IntVec3 origin, Hediff link) => LinkDistance(target, origin, link.pawn.Map);

    private static IEnumerable<CodeInstruction> WordLinks(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, ThisType, Method(typeof(List<Pawn>), nameof(List<Pawn>.GetEnumerator)), nameof(WordRecipients),
            new CodeInstruction(OpCodes.Ldarg_0));

    private static List<Pawn>.Enumerator WordRecipients(List<Pawn> pawns, Ability word)
    {
        var caster = word.pawn;
        var bands = ABBands.CompOf(caster?.Map);
        if (bands?.Banded != true || pawns.All(pawn => pawn?.Map == caster.Map &&
            PsycastMethods.SameFloor(bands, caster.Position, pawn.Position)))
            return pawns.GetEnumerator();
        return pawns.FindAll(pawn => pawn?.Map == caster.Map &&
            (PsycastMethods.SameFloor(bands, caster.Position, pawn.Position) ||
             !pawn.Dead && !float.IsPositiveInfinity(LinkDistance(pawn.Position, caster.Position, caster.Map)) &&
             word.def.targetingParametersList.FirstOrDefault()?.CanTarget(new TargetInfo(pawn)) == true &&
             word.AbilityModExtensions.All(extension => extension.ValidateTarget(pawn, word, false)))).GetEnumerator();
    }

    private static IEnumerable<CodeInstruction> DrawLinks(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, ThisType, Method(typeof(GenDraw), nameof(GenDraw.DrawLineBetween), typeof(Vector3), typeof(Vector3),
            typeof(SimpleColor), typeof(float)), nameof(DrawLink), new CodeInstruction(OpCodes.Ldarg_0));

    private static void DrawLink(Vector3 target, Vector3 origin, SimpleColor color, float width, Hediff link)
    {
        if (!BandCompatibility.IsOtherBand(link.pawn.Map, origin.ToIntVec3(), target.ToIntVec3()))
            GenDraw.DrawLineBetween(target, origin, color, width);
    }

    private static bool Marked(Projectile shot) => shot != null && relayed.TryGetValue(shot, out _);
    internal static void Mark(Projectile shot) => relayed.GetOrCreateValue(shot);

    internal static void ScribeShot(Projectile __instance)
    {
        if (Scribe.mode is not (LoadSaveMode.Saving or LoadSaveMode.LoadingVars))
            return;
        bool marked = Marked(__instance);
        Scribe_Values.Look(ref marked, "aasbext_nativeRelayShot", false);
        if (Scribe.mode != LoadSaveMode.LoadingVars)
            return;
        var exit = IntVec3.Invalid;
        var growing = IntVec3.Invalid;
        bool chain = false, ray = false, sustained = false;
        float covered = 0f;
        Scribe_Values.Look(ref exit, "aasbext_shaftExit", IntVec3.Invalid);
        Scribe_Values.Look(ref growing, "aasbext_frontEntry", IntVec3.Invalid);
        Scribe_Values.Look(ref chain, "aasbext_shaftChain", false);
        Scribe_Values.Look(ref ray, "aasbext_shaftBeam", false);
        Scribe_Values.Look(ref sustained, "aasbext_shaftSustained", false);
        Scribe_Values.Look(ref covered, "aasbext_shaftCovered", 0f);
        bool legacyFlight = exit.IsValid || growing.IsValid || ray || sustained;
        if (legacyFlight || marked || chain || covered > 0f)
            LongEventHandler.ExecuteWhenFinished(() =>
            {
                if (!legacyFlight && PsycastMethods.Delivery && ImpactReady)
                    Mark(__instance);
                else if (!__instance.Destroyed)
                    __instance.Destroy();
            });
    }
}
