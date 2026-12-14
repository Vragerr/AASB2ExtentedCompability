using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility;

internal static class CeleTechTurrets
{
    internal const string Package = "tot.celetech.mkiii";
    internal const string Owner = CompatibilityStatus.HarmonyId + ".celetech";
    private static Type turretClass;
    private static FieldInfo topOwner, topDestination;
    private static Func<Building_Turret, float> effectiveRange;
    internal static bool Ready { get; private set; }

    internal static bool Enabled => Ready && BandProjectileFlight.Enabled &&
        CompatibilityStatus.FloorSettings?.EnableCeleTechTurrets == true && ABCombatV2.Enabled;

    internal static void Install()
    {
        if (!ModsConfig.IsActive(Package))
            return;
        var harmony = new Harmony(Owner);
        try
        {
            turretClass = TypeOf("Building_CMCTurretGun");
            var ciws = TypeOf("Building_CMCTurretGun_CIWS");
            var aa = TypeOf("Building_CMCTurretGun_AAAS");
            var battery = TypeOf("Building_CMCTurretGun_MainBattery");
            var top = TypeOf("CMCTurretTop");
            topOwner = AccessTools.DeclaredField(top, "parentTurret");
            topDestination = AccessTools.DeclaredField(top, "destRotationInt");
            NativePatchContract.Require(null, turretClass?.IsSubclassOf(typeof(Building_Turret)) == true &&
                topOwner?.FieldType == turretClass && topDestination?.FieldType == typeof(float) && ciws?.BaseType == turretClass && aa?.BaseType == turretClass &&
                battery?.BaseType == turretClass, "CeleTech turret hierarchy");
            var getter = AccessTools.PropertyGetter(turretClass, "EffectiveRangeForTurret");
            NativePatchContract.Require(getter, getter?.ReturnType == typeof(float), "Effective turret range");
            var readRange = HarmonyLib.MethodInvoker.GetHandler(getter);
            effectiveRange = turret => (float)readRange(turret, Array.Empty<object>());

            void Rewrite(Type type, string name, string patch, Type[] args = null) =>
                harmony.Patch(AccessTools.DeclaredMethod(type, name, args), transpiler: Hook(patch));

            foreach (var type in new[] { turretClass, battery })
                Rewrite(type, nameof(Building_Turret.OrderAttack), nameof(TargetDistances), new[] { typeof(LocalTargetInfo) });
            Rewrite(turretClass, "IsTargetStillValid", nameof(TargetDistances));
            Rewrite(turretClass, "CanTargetNow", nameof(ThingDistances));
            Rewrite(turretClass, "ScoreTarget", nameof(ThingDistances));

            foreach (var type in new[] { ciws, aa })
                Rewrite(type, "CanEngageTarget", nameof(TargetDistances), new[] { typeof(LocalTargetInfo) });
            foreach (var type in new[] { turretClass, aa })
                Rewrite(type, "TestForTarget", nameof(CurrentAngle));
            Rewrite(ciws, "BeginBurst", nameof(CurrentAngle));
            Rewrite(top, "TurretTopTick", nameof(TopAngle));
            Rewrite(top, "ForceFaceTarget", nameof(TopAngle));

            var radar = TypeOf("MissileDefenseManager");
            Rewrite(radar, "AssignPass", nameof(RadarDistances));
            Rewrite(radar, "EstimateInterceptTicks_NoRotation", nameof(RadarTravel));

            harmony.Patch(AccessTools.DeclaredMethod(aa, nameof(Building_Turret.OrderAttack), new[] { typeof(LocalTargetInfo) }),
                prefix: Hook(nameof(OrderAllowed)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Verb_LaunchProjectile), "TryCastShot"),
                prefix: Hook(nameof(ShotAllowed)));
            harmony.Patch(AccessTools.DeclaredMethod(TypeOf("Verb_ShootMultiTarget"), "TryCastShot"),
                prefix: Hook(nameof(ShotAllowed)));
            CeleTechPayloads.Install(harmony);
            CeleTechLaser.Install(harmony);
            Ready = true;
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(Owner);
            IntegrationStatus.NoteFailure("CeleTech turrets", "native target and payload contracts", error);
        }
        if (Ready)
        {
            InstallMuzzleDirection();
            CeleTechPayloads.InstallProjectileArt();
        }
    }

    internal static Type TypeOf(string name) => AccessTools.TypeByName("CeleTech.Base." + name);
    private static HarmonyMethod Hook(string name) => new(typeof(CeleTechTurrets), name);
    internal static bool Owns(Thing caster) => Enabled && turretClass?.IsInstanceOfType(caster) == true;

    internal static bool UsesCrossFloorExecution(Verb verb) =>
        Enabled && (Owns(verb?.Caster) || CeleTechPayloads.IsInstant(verb));

    internal static bool UsesPayloadRoute(Thing caster, Projectile shot) =>
        Owns(caster) || Enabled && caster is Building_Turret && CeleTechPayloads.IsInstant(shot);

    internal static bool Crosses(Map map, IntVec3 origin, LocalTargetInfo target, out ABBandMap bands)
    {
        bands = ABBands.CompOf(map);
        return target.IsValid && bands?.Banded == true && bands.BandOf(origin) != bands.BandOf(target.Cell);
    }

    internal static bool TryRoute(Verb verb, IntVec3 origin, LocalTargetInfo target, ABBandMap bands, out ABShotSolution route)
    {
        route = default;
        if (verb?.Caster?.Map is not Map map || !origin.InBounds(map) || !target.Cell.InBounds(map))
            return false;
        if (!ABCombatV2.TrySolve(verb, origin, target, out route, ignoreRange: true))
            return false;
        // The Main Battery retains its world action. Local overhead weapons still need an open column.
        if (route.overhead && !ABShaft.TrySolve(map, origin, target.Cell, float.MaxValue, 0f, false, out route))
            return false;
        return route.opening.IsValid && BandDraw.ColumnOpen(map, bands, route.opening,
            Math.Max(route.rootBand, route.targetBand), Math.Min(route.rootBand, route.targetBand));
    }

    internal static bool CanCommit(Verb verb, LocalTargetInfo target)
    {
        if (verb?.Caster is not Building_Turret turret || !UsesCrossFloorExecution(verb) ||
            !Crosses(turret.Map, turret.Position, target, out var bands))
            return true;
        return TryAttackRoute(turret, verb, target, bands, out _);
    }

    internal static bool TryAttackRoute(Building_Turret turret, Verb verb, LocalTargetInfo target,
        ABBandMap bands, out ABShotSolution route)
    {
        route = default;
        return CeleTechPayloads.Accepts(verb) && TryRoute(verb, turret.Position, target, bands, out route) &&
            route.distance >= verb.verbProps.EffectiveMinRange(target, turret) &&
            route.distance <= (Owns(turret) ? Math.Min(verb.EffectiveRange, effectiveRange(turret)) : verb.EffectiveRange);
    }

    private static bool ShotAllowed(Verb __instance) => CanCommit(__instance, __instance.CurrentTarget);

    private static bool OrderAllowed(Building_Turret __instance, LocalTargetInfo __0) =>
        !Owns(__instance) || CanCommit(__instance.AttackVerb, __0);

    private static IEnumerable<CodeInstruction> TargetDistances(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
        RewriteGeometry(instructions, original, OpCodes.Ldarg_1, false);

    private static IEnumerable<CodeInstruction> ThingDistances(IEnumerable<CodeInstruction> instructions, MethodBase original) =>
        RewriteGeometry(instructions, original, original.Name == "ScoreTarget" ? OpCodes.Ldarg_2 : OpCodes.Ldarg_1, true);

    private static IEnumerable<CodeInstruction> RewriteGeometry(IEnumerable<CodeInstruction> instructions, MethodBase original,
        OpCode target, bool thing)
    {
        var length = AccessTools.PropertyGetter(typeof(IntVec3), nameof(IntVec3.LengthHorizontal));
        var squared = AccessTools.PropertyGetter(typeof(IntVec3), nameof(IntVec3.LengthHorizontalSquared));
        var los = AccessTools.DeclaredMethod(typeof(GenSight), nameof(GenSight.LineOfSight), new[] {
            typeof(IntVec3), typeof(IntVec3), typeof(Map), typeof(bool), typeof(Func<IntVec3, bool>), typeof(int), typeof(int)
        });
        var body = instructions.ToList();
        var reads = body.Where(op => op.Calls(length) || op.Calls(squared)).ToArray();
        NativePatchContract.Require(original, reads.Length == (original.Name == "OrderAttack" ? 2 : 1), "Native turret range reads");
        foreach (var read in reads)
        {
            var name = read.Calls(squared) ? nameof(SquaredDistance) : nameof(Distance);
            NativePatchContract.Replace(body, read, AccessTools.DeclaredMethod(typeof(CeleTechTurrets), name), Arguments());
        }
        foreach (var read in body.Where(op => op.Calls(los)).ToArray())
            NativePatchContract.Replace(body, read, AccessTools.DeclaredMethod(typeof(CeleTechTurrets), nameof(LineOfSight)), Arguments());
        if (original.Name == "ScoreTarget")
            ReplaceAngle(body, Arguments());
        return body;

        CodeInstruction[] Arguments() => thing ? new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(target),
            new CodeInstruction(OpCodes.Newobj, AccessTools.Constructor(typeof(LocalTargetInfo), new[] { typeof(Thing) })) } :
            new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(target) };
    }

    private static IEnumerable<CodeInstruction> RadarDistances(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var length = AccessTools.PropertyGetter(typeof(IntVec3), nameof(IntVec3.LengthHorizontal));
        var position = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Position));
        var subtract = AccessTools.DeclaredMethod(typeof(IntVec3), "op_Subtraction");
        var body = instructions.ToList();
        var site = body.Single(op => op.Calls(length));
        int index = body.IndexOf(site);
        NativePatchContract.Require(original, index >= 7 && body[index - 7].IsLdloc() &&
            body[index - 6].Calls(position) && body[index - 5].IsLdloc() &&
            body[index - 4].Calls(position) && body[index - 3].Calls(subtract),
            "Native radar range operands");
        NativePatchContract.Replace(body, site, AccessTools.DeclaredMethod(typeof(CeleTechTurrets), nameof(RadarRange)),
            new CodeInstruction(body[index - 7].opcode, body[index - 7].operand),
            new CodeInstruction(body[index - 5].opcode, body[index - 5].operand));
        return body;
    }

    private static float RadarRange(ref IntVec3 delta, Thing target, Building_Turret turret) =>
        Distance(ref delta, turret, target);

    private static IEnumerable<CodeInstruction> RadarTravel(IEnumerable<CodeInstruction> instructions) =>
        NativePatchContract.ReplaceCall(instructions, typeof(CeleTechTurrets),
            AccessTools.PropertyGetter(typeof(Vector3), nameof(Vector3.magnitude)), nameof(RadarTravelDistance),
            new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_2));

    private static float RadarTravelDistance(ref Vector3 delta, Building_Turret turret, Thing target)
    {
        if (!Owns(turret) || !Crosses(turret.Map, turret.Position, target, out var bands))
            return delta.magnitude;
        return TryRoute(turret.AttackVerb, turret.Position, target, bands, out var route)
            ? route.distance : float.PositiveInfinity;
    }

    private static float Distance(ref IntVec3 delta, Building_Turret turret, LocalTargetInfo target)
    {
        if (!Owns(turret) || !Crosses(turret.Map, turret.Position, target, out var bands))
            return delta.LengthHorizontal;
        return CeleTechPayloads.Accepts(turret.AttackVerb) && TryRoute(turret.AttackVerb, turret.Position, target, bands, out var route)
            ? route.distance : float.PositiveInfinity;
    }

    private static float SquaredDistance(ref IntVec3 delta, Building_Turret turret, LocalTargetInfo target)
    {
        if (!Owns(turret) || !Crosses(turret.Map, turret.Position, target, out _))
            return delta.LengthHorizontalSquared;
        float distance = Distance(ref delta, turret, target);
        return distance * distance;
    }

    private static bool LineOfSight(IntVec3 a, IntVec3 b, Map map, bool skip, Func<IntVec3, bool> validator,
        int xOffset, int zOffset, Building_Turret turret, LocalTargetInfo target) =>
        Owns(turret) && Crosses(map, a, target, out var bands)
            ? TryRoute(turret.AttackVerb, a, target, bands, out _)
            : GenSight.LineOfSight(a, b, map, skip, validator, xOffset, zOffset);

    private static IEnumerable<CodeInstruction> CurrentAngle(IEnumerable<CodeInstruction> instructions) =>
        ReplaceCurrentAngle(instructions, new CodeInstruction(OpCodes.Ldarg_0));

    private static IEnumerable<CodeInstruction> TopAngle(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var body = instructions.ToList();
        var load = new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, topOwner) };
        var read = body.Single(op => op.Calls(Angle));
        var target = original.Name == "ForceFaceTarget"
            ? new[] { new CodeInstruction(OpCodes.Ldarg_1) }
            : new[] { new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, topOwner),
                new CodeInstruction(OpCodes.Callvirt,
                    AccessTools.PropertyGetter(typeof(Building_Turret), nameof(Building_Turret.CurrentTarget))) };
        NativePatchContract.Replace(body, read, AccessTools.DeclaredMethod(typeof(CeleTechTurrets), nameof(TopAim)),
            load.Concat(target).Append(new CodeInstruction(OpCodes.Ldarg_0))
                .Append(new CodeInstruction(OpCodes.Ldfld, topDestination)).ToArray());
        return body;
    }

    private static IEnumerable<CodeInstruction> ReplaceCurrentAngle(IEnumerable<CodeInstruction> instructions,
        params CodeInstruction[] load) => NativePatchContract.ReplaceCall(instructions, typeof(CeleTechTurrets),
            Angle, nameof(AngleToCurrent), load);

    private static MethodInfo Angle => AccessTools.DeclaredMethod(typeof(Vector3Utility), nameof(Vector3Utility.AngleFlat),
        new[] { typeof(Vector3) });

    private static void ReplaceAngle(List<CodeInstruction> body, CodeInstruction[] load) =>
        NativePatchContract.Replace(body, body.Single(op => op.Calls(Angle)),
            AccessTools.DeclaredMethod(typeof(CeleTechTurrets), nameof(AngleToTarget)), load);

    private static float AngleToCurrent(Vector3 delta, Building_Turret turret) => AngleToTarget(delta, turret, turret.CurrentTarget);

    private static float AngleToTarget(Vector3 delta, Building_Turret turret, LocalTargetInfo target) =>
        TryOpeningAngle(turret, target, out var angle) ? angle : delta.AngleFlat();

    private static float TopAim(Vector3 delta, Building_Turret turret, LocalTargetInfo target, float previous)
    {
        if (!Owns(turret) || !Crosses(turret.Map, turret.Position, target, out var bands))
            return delta.AngleFlat();
        return TryOpeningDirection(turret, turret.AttackVerb, target, bands, out var direction) ? direction.AngleFlat() : previous;
    }

    internal static bool TryOpeningAngle(Building_Turret turret, LocalTargetInfo target, out float angle)
    {
        angle = default;
        if (!Owns(turret) || !Crosses(turret.Map, turret.Position, target, out var bands) ||
            !TryOpeningDirection(turret, turret.AttackVerb, target, bands, out var direction))
            return false;
        angle = direction.AngleFlat();
        return true;
    }

    private static bool TryOpeningDirection(Building_Turret turret, Verb verb, LocalTargetInfo target, ABBandMap bands, out Vector3 direction)
    {
        direction = default;
        if (!TryRoute(verb, turret.Position, target, bands, out var route))
            return false;
        direction = bands.Translate(route.opening, route.rootBand).ToVector3Shifted() - turret.DrawPos;
        return direction.MagnitudeHorizontalSquared() > 0.0001f;
    }

    private static void InstallMuzzleDirection()
    {
        try
        {
            if (!ModsConfig.IsActive("issaczhuang.muzzleflash"))
                return;
            var type = AccessTools.TypeByName("MuzzleFlash.Patch.HarmonyPatch_Verb");
            var method = AccessTools.DeclaredMethod(type, "Postfix", new[] { typeof(Verb), typeof(int) });
            new Harmony(Owner + ".muzzle").Patch(method, transpiler: Hook(nameof(LocalMuzzleDirection)));
        }
        catch (Exception error)
        {
            IntegrationStatus.NoteFailure("CeleTech turrets", "optional muzzle direction", error);
        }
    }

    private static IEnumerable<CodeInstruction> LocalMuzzleDirection(IEnumerable<CodeInstruction> code) =>
        NativePatchContract.ReplaceCall(code, typeof(CeleTechTurrets),
            AccessTools.DeclaredMethod(typeof(Vector3), "op_Subtraction", new[] { typeof(Vector3), typeof(Vector3) }),
            nameof(MuzzleDirection), new CodeInstruction(OpCodes.Ldarg_0));

    private static Vector3 MuzzleDirection(Vector3 target, Vector3 origin, Verb verb) =>
        verb.Caster is Building_Turret turret && Owns(turret) &&
        Crosses(turret.Map, turret.Position, verb.CurrentTarget, out var bands) &&
        TryOpeningDirection(turret, verb, verb.CurrentTarget, bands, out var direction) ? direction : target - origin;
}
