using System;
using System.Linq;
using AsAboveSoBelow;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility;

// Legacy homing can choose its own final leg after arrival at the receiving floor.
// Turn-limited guidance still needs a trajectory contract at the aperture itself.
internal static class BandProjectileHoming
{
    internal static readonly Type Component = AccessTools.TypeByName("VEF.Weapons.CompHomingProjectile");
    private static Func<ThingComp, bool> smart;
    private static AccessTools.FieldRef<object, Vector3> launchCell;
    private static bool ready;

    internal static void Install()
    {
        if (Component == null)
            return;
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projectile-guidance");
        try
        {
            var launch = AccessTools.TypeByName("VEF.Weapons.VanillaExpandedFramework_Projectile_Launch_Patch");
            var steering = AccessTools.TypeByName("VEF.Weapons.VanillaExpandedFramework_Projectile_Tick_Patch");
            var start = AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.Launch), BandProjectileFlight.LaunchArguments);
            var tick = AccessTools.DeclaredMethod(typeof(Projectile), "Tick");
            if (Harmony.GetPatchInfo(start)?.Postfixes.Any(patch => patch.PatchMethod.DeclaringType == launch) != true ||
                Harmony.GetPatchInfo(tick)?.Postfixes.Any(patch => patch.PatchMethod.DeclaringType == steering) != true)
                return;
            var mode = AccessTools.PropertyGetter(Component, "SmartMode");
            smart = MethodInvoker.GetHandler(mode) is { } get ? comp => (bool)get(comp) : null;
            launchCell = AccessTools.FieldRefAccess<object, Vector3>(AccessTools.DeclaredField(Component, "originLaunchCell"));
            var set = AccessTools.DeclaredMethod(launch, "SetDestination", new[] { typeof(Projectile), typeof(Vector3) });
            harmony.Patch(AccessTools.DeclaredMethod(Component, "CanChangeTrajectory"),
                prefix: new HarmonyMethod(typeof(BandProjectileHoming), nameof(SteerOnReceivingFloor)));
            harmony.Patch(set, prefix: new HarmonyMethod(typeof(BandProjectileHoming), nameof(ApplyCorrection)));
            ready = true;
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Projectile flight", "external guidance", error);
        }
    }

    internal static bool Supports(ThingComp comp) => ready && smart != null && !smart(comp);

    private static bool SteerOnReceivingFloor(ThingComp __instance, ref bool __result)
    {
        if (__instance.parent is Projectile shot && BandProjectileFlight.Carries(shot))
        {
            if (BandProjectileFlight.CanSteer(shot, shot.intendedTarget.Cell, out var from))
            {
                launchCell(__instance) = from;
                return true;
            }
            __result = false;
            return false;
        }
        return true;
    }

    private static bool ApplyCorrection(Projectile projectile, Vector3 destination)
    {
        if (BandProjectileFlight.IsLaunching(projectile) || !BandProjectileFlight.Carries(projectile) ||
            !projectile.AllComps.Any(comp => Component.IsInstanceOfType(comp)))
            return true;
        if (!BandProjectileFlight.CanSteer(projectile, destination.ToIntVec3(), out _))
            return false;
        BandProjectileFlight.HandOffSteering(projectile);
        return true;
    }
}
