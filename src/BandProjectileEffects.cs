using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using AsAboveSoBelow;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility;

// The single-stage effect tracker already owns animation, trails and impact.
// Supply the same local segment and clock to both its graphics and native collision.
internal static class BandProjectileEffects
{
    private static MethodInfo calculate;
    private static AccessTools.FieldRef<object, Thing> parent;
    private static AccessTools.FieldRef<object, Vector3> previousExact, previousVisual, currentExact, currentVisual;
    private static AccessTools.FieldRef<object, float> previousHeight, currentHeight;
    private static AccessTools.FieldRef<object, Quaternion> rotation;
    private static AccessTools.FieldRef<object, int> duration;
    private static Type extension;
    private static FieldInfo progress, lateral, lateralMagnitude, tracking, varyingHeight;
    private static readonly ConditionalWeakTable<Type, Contract> contracts = new();
    private sealed record Contract(FieldInfo Tracker);
    private static bool ready;

    internal static void Install()
    {
        if (AccessTools.TypeByName("EccentricProjectiles.ProjectileEffectTracker") is not { } tracker)
            return;
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projectile-effects");
        try
        {
            var utility = tracker.Assembly.GetType("EccentricProjectiles.ProjectileUtility", true);
            extension = tracker.Assembly.GetType("EccentricProjectiles.ModExtension_ProjectileEffects", true);
            calculate = AccessTools.DeclaredMethod(utility, "CalculateExactPosition",
                new[] { typeof(Thing), tracker, typeof(Vector3), typeof(Vector3), typeof(float) });
            AccessTools.FieldRef<object, T> Field<T>(string name) =>
                AccessTools.FieldRefAccess<object, T>(AccessTools.DeclaredField(tracker, name));
            parent = Field<Thing>("parent");
            previousExact = Field<Vector3>("previousExactPosition");
            previousVisual = Field<Vector3>("previousVisualPosition");
            currentExact = Field<Vector3>("currentExactPosition");
            currentVisual = Field<Vector3>("currentVisualPosition");
            previousHeight = Field<float>("previousVisualHeight");
            currentHeight = Field<float>("currentVisualHeight");
            rotation = Field<Quaternion>("destinationRotation");
            duration = Field<int>("parentDuration");
            progress = AccessTools.DeclaredField(extension, "progress");
            lateral = AccessTools.DeclaredField(extension, "lateralOffset");
            lateralMagnitude = AccessTools.DeclaredField(extension, "lateralOffsetMagnitude");
            tracking = AccessTools.DeclaredField(extension, "activeTracking");
            varyingHeight = AccessTools.DeclaredField(extension, "useVariableHeightFactor");
            HarmonyMethod Hook(string name) => new(typeof(BandProjectileEffects), name);
            harmony.Patch(calculate, prefix: Hook(nameof(SupplyPosition)), postfix: Hook(nameof(KeepTrailLocal)));
            harmony.Patch(AccessTools.DeclaredMethod(tracker, "PreTick"), prefix: Hook(nameof(SupplySegment)));
            harmony.Patch(AccessTools.DeclaredMethod(tracker, "PostLaunch"), prefix: Hook(nameof(SupplySegment)));
            ready = true;
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Projectile flight", "external effect tracker", error);
        }
    }

    private static Contract Detect(Type type)
    {
        var position = AccessTools.Method(type, "CalculateExactPosition", Type.EmptyTypes);
        var field = position?.DeclaringType == null ? null : AccessTools.Field(position.DeclaringType, "effects");
        return new(field != null && field.FieldType == calculate.GetParameters()[1].ParameterType &&
            AccessTools.Method(type, "ImpactSomething")?.DeclaringType == typeof(Projectile) &&
            PatchProcessor.GetOriginalInstructions(position).Count(call => call.Calls(calculate)) == 1 &&
            AccessTools.Method(type, "TickInterval", new[] { typeof(int) })?.DeclaringType == position.DeclaringType &&
            AccessTools.Method(type, nameof(Projectile.Launch), BandProjectileFlight.LaunchArguments)?.DeclaringType == position.DeclaringType
                ? field : null);
    }

    internal static bool Supports(Projectile shot)
    {
        if (!ready || contracts.GetValue(shot.GetType(), Detect).Tracker?.GetValue(shot) == null)
            return false;
        var def = shot.def.modExtensions?.FirstOrDefault(extension.IsInstanceOfType);
        return def == null || progress.GetValue(def) == null &&
            (lateral.GetValue(def) == null || lateralMagnitude.GetValue(def) is FloatRange { min: 0f, max: 0f }) &&
            !(bool)tracking.GetValue(def) && !(bool)varyingHeight.GetValue(def);
    }

    internal static void RestoreClock(Projectile shot, int ticks)
    {
        if (ready && contracts.GetValue(shot.GetType(), Detect).Tracker?.GetValue(shot) is { } tracker)
            duration(tracker) = ticks;
    }

    private static void SupplySegment(object __instance, ref Vector3 origin, ref Vector3 destination)
    {
        if (parent(__instance) is Projectile shot && BandProjectileFlight.TrySegment(shot, out var from, out var to, out _))
        {
            origin = from;
            destination = to;
        }
    }

    private static void SupplyPosition(Thing projectile, object effects, ref Vector3 origin, ref Vector3 destination)
    {
        if (projectile is Projectile shot && BandProjectileFlight.TrySegment(shot, out var from, out var to, out var current))
        {
            origin = destination = current;
            var direction = to - from;
            if (direction.MagnitudeHorizontalSquared() > 0.0001f)
                rotation(effects) = Quaternion.LookRotation(direction.Yto0());
        }
    }

    private static void KeepTrailLocal(Thing projectile, object effects)
    {
        if (projectile is Projectile shot && BandProjectileFlight.Carries(shot) &&
            ABBands.CompOf(shot.Map) is { } bands &&
            bands.BandOf(previousExact(effects).ToIntVec3()) != bands.BandOf(currentExact(effects).ToIntVec3()))
        {
            previousExact(effects) = currentExact(effects);
            previousVisual(effects) = currentVisual(effects);
            previousHeight(effects) = currentHeight(effects);
        }
    }
}
