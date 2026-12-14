using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Reflection.Emit;
using AsAboveSoBelow;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility;

internal static class BandDraw
{
    private static readonly Func<Map, ABBandMap, IntVec3, int, int, bool> columnOpen =
        AccessTools.DeclaredMethod(typeof(ABShaft), "ColumnOpen", new[] { typeof(Map), typeof(ABBandMap), typeof(IntVec3), typeof(int), typeof(int) })
            ?.CreateDelegate<Func<Map, ABBandMap, IntVec3, int, int, bool>>();

    internal static bool ColumnOpen(Map map, ABBandMap bands, IntVec3 cell, int upper, int lower) =>
        columnOpen?.Invoke(map, bands, bands.Translate(cell, upper), upper, lower) == true;

    [ThreadStatic] private static (float drop, float raw) relay;
    internal static bool Enabled => CompatibilityStatus.FloorSettings?.EnableDynamicProjection == true;
    private static float Drop => relay.drop != 0f ? relay.drop : ABBelowDynamicDraw.RealtimeDropZ;

    private static readonly ConditionalWeakTable<Map, List<System.WeakReference<Projectile>>> moving = new();
    private static Action<Thing, Vector3> drawNative;
    [ThreadStatic] private static Thing projectedEffect;
    [ThreadStatic] private static bool spanProjected;
    private static readonly Dictionary<IntVec3, IntVec3> moteWindows = new();

    internal static void Observe(Projectile projectile)
    {
        if (Enabled && projectile.Map is Map map)
            moving.GetOrCreateValue(map).Add(new System.WeakReference<Projectile>(projectile));
    }

    internal static void Install()
    {
        var native = AccessTools.DeclaredMethod(typeof(ABCombatRelay), "DrawAt", new[] { typeof(Thing), typeof(Vector3) });
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projected-draw-location");
        try
        {
            if (native?.ReturnType != typeof(void) || !native.IsStatic)
                throw new MissingMethodException("ABCombatRelay", "DrawAt");
            harmony.Patch(native, prefix: new HarmonyMethod(typeof(BandDraw), nameof(Begin)),
                finalizer: new HarmonyMethod(typeof(BandDraw), nameof(End)));
            drawNative = native.CreateDelegate<Action<Thing, Vector3>>();
            harmony.Patch(AccessTools.DeclaredMethod(typeof(ABCombatRelay), nameof(ABCombatRelay.Draw)),
                postfix: new HarmonyMethod(typeof(BandDraw), nameof(DrawFromBelow)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Dynamic projection", "native relay draw", error);
        }
    }

    internal static void InstallMotes()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projected-mote-origin");
        try
        {
            var draw = AccessTools.GetDeclaredMethods(typeof(Graphic_Mote)).Single(method => method.IsStatic &&
                method.Name == "DrawMote" && method.GetParameters().Any(parameter => parameter.ParameterType == typeof(Thing)));
            var beam = AccessTools.DeclaredMethod(typeof(CompOrbitalBeam), nameof(CompOrbitalBeam.PostDraw));
            var mesh = AccessTools.DeclaredMethod(typeof(Graphics), nameof(Graphics.DrawMesh), new[] {
                typeof(Mesh), typeof(Matrix4x4), typeof(Material), typeof(int), typeof(Camera), typeof(int), typeof(MaterialPropertyBlock)
            });
            NativePatchContract.RequireCalls(beam, mesh, 2, "Orbital beam shaft and end cap");
            harmony.Patch(beam, prefix: new HarmonyMethod(typeof(BandDraw), nameof(BeginOrbitalBeam))
            {
                priority = Priority.First,
                before = new[] { "rimworld.aRandomKiwi.PPP", "Krkr.Rule56" }
            }, finalizer: new HarmonyMethod(typeof(BandDraw), nameof(EndEffect)));
            RoutedAttachedMotes.Install();
            TryInstallBeamSpans();
            TryInstallBeamEmission();
            TryInstallTrailPlanes();
            TryInstallWarmupParticles();
            TryInstallWeaponOrbit();
            harmony.Patch(draw, prefix: new HarmonyMethod(typeof(BandDraw), nameof(BeginMote)),
                transpiler: new HarmonyMethod(typeof(BandDraw), nameof(MoteOrigin)),
                finalizer: new HarmonyMethod(typeof(BandDraw), nameof(EndEffect)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Dynamic projection", "mote origin", error);
        }
    }

    private static void TryInstallWeaponOrbit()
    {
        try
        {
            var owner = AccessTools.TypeByName("Flourish.Patch_PawnRenderUtility_DrawEquipmentAiming");
            if (owner == null || !ModsConfig.IsActive("astryl.flourish"))
                return;
            var orbit = AccessTools.DeclaredMethod(owner, "ApplyWeaponOffsets");
            if (orbit == null)
                return;
            new Harmony(CompatibilityStatus.HarmonyId + ".projected-weapon-orbit").Patch(orbit,
                transpiler: new HarmonyMethod(typeof(BandDraw), nameof(ProjectWeaponOrbit)));
        }
        catch (Exception error)
        {
            IntegrationStatus.NoteFailure("Dynamic projection", "animated equipment orbit", error);
        }
    }

    private static IEnumerable<CodeInstruction> ProjectWeaponOrbit(IEnumerable<CodeInstruction> instructions, System.Reflection.MethodBase original)
    {
        var drawPos = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawPos));
        NativePatchContract.RequireCalls(original, drawPos, 1, "Animated equipment orbit pivot");
        return NativePatchContract.ReplaceCall(instructions, typeof(BandDraw), drawPos, nameof(WeaponOrbitPivot));
    }

    private static Vector3 WeaponOrbitPivot(Thing pawn)
    {
        var pivot = pawn.DrawPos;
        if (Enabled)
            pivot.z += ABBelowDynamicDraw.BelowDrawOffsetZ;
        return pivot;
    }

    private static Action<Mesh, Matrix4x4, Material, int> beamMesh;

    private static void TryInstallBeamSpans()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projected-beam-span");
        try
        {
            var mesh = AccessTools.DeclaredMethod(typeof(Graphics), nameof(Graphics.DrawMesh),
                new[] { typeof(Mesh), typeof(Matrix4x4), typeof(Material), typeof(int) });
            beamMesh = mesh.CreateDelegate<Action<Mesh, Matrix4x4, Material, int>>();
            foreach (var name in new[] { "VEF.Weapons.BeamDraw", "VEF.Weapons.LaserBeamGraphic" })
                if (AccessTools.TypeByName(name) is { } native)
                    harmony.Patch(AccessTools.DeclaredMethod(native, "DrawAt"),
                        transpiler: new HarmonyMethod(typeof(BandDraw), nameof(ProjectBeamSpan)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Dynamic projection", "beam span", error);
        }
    }

    private static Action<Projectile, Vector3, Vector3> spawnBeam;
    private static readonly AccessTools.FieldRef<Projectile, Vector3> BeamOrigin =
        AccessTools.FieldRefAccess<Projectile, Vector3>("origin");

    private static void TryInstallBeamEmission()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projected-beam-emission");
        try
        {
            if (AccessTools.TypeByName("VEF.Weapons.LaserBeam") is not { } native)
                return;
            var spawn = AccessTools.DeclaredMethod(native, "SpawnBeam", new[] { typeof(Vector3), typeof(Vector3) });
            spawnBeam = AccessTools.MethodDelegate<Action<Projectile, Vector3, Vector3>>(spawn, virtualCall: false);
            harmony.Patch(AccessTools.DeclaredMethod(native, "Impact"),
                transpiler: new HarmonyMethod(typeof(BandDraw), nameof(LocalBeamEmission)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Dynamic projection", "beam emission", error);
        }
    }

    private static IEnumerable<CodeInstruction> LocalBeamEmission(IEnumerable<CodeInstruction> instructions, System.Reflection.MethodBase original) =>
        NativePatchContract.ReplaceCall(instructions, typeof(BandDraw), AccessTools.DeclaredMethod(original.DeclaringType,
            "SpawnBeam", new[] { typeof(Vector3), typeof(Vector3) }), nameof(EmitBeamSegments));

    private static void EmitBeamSegments(Projectile shot, Vector3 a, Vector3 b)
    {
        if (BandProjectileFlight.Carries(shot))
        {
            var end = shot.ExactPosition;
            var localOrigin = BeamOrigin(shot);
            if ((b - localOrigin).MagnitudeHorizontalSquared() > (end - localOrigin).MagnitudeHorizontalSquared())
                b = new Vector3(end.x, b.y, end.z);
        }
        if (!BandProjectileFlight.TryEffectSegments(shot, out var start, out var entrance, out var exit))
        {
            spawnBeam(shot, a, b);
            return;
        }
        var original = BeamOrigin(shot);
        try
        {
            start.y = entrance.y = exit.y = b.y;
            if ((entrance - start).MagnitudeHorizontalSquared() > 0.0001f)
            {
                BeamOrigin(shot) = start;
                spawnBeam(shot, start, entrance);
            }
            if ((b - exit).MagnitudeHorizontalSquared() > 0.0001f)
            {
                BeamOrigin(shot) = exit;
                spawnBeam(shot, exit, b);
            }
        }
        finally { BeamOrigin(shot) = original; }
    }

    private static IEnumerable<CodeInstruction> ProjectBeamSpan(IEnumerable<CodeInstruction> instructions, System.Reflection.MethodBase original) =>
        NativePatchContract.ReplaceCall(instructions, typeof(BandDraw), beamMesh.Method, nameof(DrawBeamSpan),
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(original.DeclaringType, "a")),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(original.DeclaringType, "b")));

    private static void DrawBeamSpan(Mesh mesh, Matrix4x4 matrix, Material material, int layer, Thing beam, Vector3 start, Vector3 end)
    {
        SubmitSpan(beam, start, end, mesh, matrix, material, layer, beamMesh);
    }

    private static void TryInstallWarmupParticles()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projected-warmup");
        try
        {
            WarmingVerb = AccessTools.FieldRefAccess<Stance_Warmup, Verb>("verb");
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Stance_Warmup), nameof(Stance_Warmup.InitEffects)),
                transpiler: new HarmonyMethod(typeof(BandDraw), nameof(LocalWarmupTrigger)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Stance_Warmup), nameof(Stance_Warmup.StanceTick)),
                transpiler: new HarmonyMethod(typeof(BandDraw), nameof(LocalWarmupTick)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Dynamic projection", "warmup particles", error);
        }
    }

    private static IEnumerable<CodeInstruction> LocalWarmupTrigger(IEnumerable<CodeInstruction> body) =>
        NativePatchContract.ReplaceCall(body, typeof(BandDraw), AccessTools.DeclaredMethod(typeof(Effecter), nameof(Effecter.Trigger),
            new[] { typeof(TargetInfo), typeof(TargetInfo), typeof(int) }), nameof(TriggerWarmup), new CodeInstruction(OpCodes.Ldarg_0));

    private static IEnumerable<CodeInstruction> LocalWarmupTick(IEnumerable<CodeInstruction> body) =>
        NativePatchContract.ReplaceCall(body, typeof(BandDraw), AccessTools.DeclaredMethod(typeof(Effecter), nameof(Effecter.EffectTick),
            new[] { typeof(TargetInfo), typeof(TargetInfo) }), nameof(TickWarmup), new CodeInstruction(OpCodes.Ldarg_0));

    private static AccessTools.FieldRef<Stance_Warmup, Verb> WarmingVerb;

    private static Effecter TriggerWarmup(Effecter effecter, TargetInfo a, TargetInfo b, int tick, Stance_Warmup stance) =>
        effecter.Trigger(a, WarmupContact(effecter, a, b, WarmingVerb(stance)), tick);

    private static void TickWarmup(Effecter effecter, TargetInfo a, TargetInfo b, Stance_Warmup stance) =>
        effecter.EffectTick(a, WarmupContact(effecter, a, b, WarmingVerb(stance)));

    private static TargetInfo WarmupContact(Effecter effecter, TargetInfo a, TargetInfo b, Verb verb)
    {
        if (verb == null || !a.IsValid || !b.IsValid || a.Map != b.Map || ABBands.CompOf(a.Map) is not { Banded: true } bands ||
            bands.BandOf(a.Cell) == bands.BandOf(b.Cell) || effecter.def.children?.All(child =>
                child.subEffecterClass?.Assembly == typeof(SubEffecter).Assembly &&
                typeof(SubEffecter_Sprayer).IsAssignableFrom(child.subEffecterClass)) != true ||
            !ABCombatV2.TrySolveWithin(verb, a.Cell, b.Cell, verb.EffectiveRange, verb.verbProps.minRange,
                out var route, out _, out _) || route.overhead || !route.opening.IsValid)
            return b;
        return new TargetInfo(bands.Translate(route.opening, route.rootBand), a.Map);
    }

    private static void TryInstallTrailPlanes()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".projected-trail-plane");
        try
        {
            var method = AccessTools.DeclaredMethod(typeof(FleckMaker), nameof(FleckMaker.ConnectingLine),
                new[] { typeof(Vector3), typeof(Vector3), typeof(FleckDef), typeof(Map), typeof(float) });
            if (method != null)
                harmony.Patch(method, prefix: new HarmonyMethod(typeof(BandDraw), nameof(KeepTrailOnPlane)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Dynamic projection", "trail plane", error);
        }
    }

    private static bool KeepTrailOnPlane(ref Vector3 __0, ref Vector3 __1, Map __3) =>
        ABBands.CompOf(__3) is not { Banded: true } bands || bands.BandOf(__0.ToIntVec3()) == bands.BandOf(__1.ToIntVec3()) ||
        BandProjectileFlight.TryClipImpactTrail(__3, __0, ref __1) || BandProjectileFlight.TryClipImpactTrail(__3, __1, ref __0);

    private static IEnumerable<CodeInstruction> MoteOrigin(IEnumerable<CodeInstruction> instructions)
    {
        var body = instructions.ToList();
        var site = body.Single(instruction => instruction.operand is System.Reflection.MethodInfo method &&
            method.Name == "get_DrawPos" && method.ReturnType == typeof(Vector3));
        NativePatchContract.Replace(body, site, AccessTools.DeclaredMethod(typeof(BandDraw), nameof(ProjectMote)));
        return body;
    }

    private static Vector3 ProjectMote(Mote mote)
    {
        var position = mote.DrawPos;
        if (Enabled)
            position.z += Drop;
        return position;
    }

    private static void BeginMote(Thing thing, out Thing __state)
    {
        __state = projectedEffect;
        projectedEffect = Enabled && Drop != 0f ? thing as Mote : null;
    }

    private static bool BeginOrbitalBeam(CompOrbitalBeam __instance, out Thing __state)
    {
        __state = projectedEffect;
        var parent = __instance.parent;
        projectedEffect = Enabled && Drop != 0f ? parent : null;
        return AllowUnprojectedEffect(parent);
    }

    private static bool AllowUnprojectedEffect(Thing parent)
    {
        if (!Enabled || Drop != 0f || GlassDynamic.DrawingThroughGlass ||
            parent?.Map is not Map map || Find.CurrentMap != map ||
            ABBands.CompOf(map) is not { Banded: true } bands)
            return true;
        int view = ABBandView.CurrentBand(map);
        return view < 0 || bands.BandOf(parent.Position) == view;
    }

    private static void EndEffect(Thing __state) => projectedEffect = __state;

    internal static bool ClipProjectedEffect(ref Mesh mesh, ref Matrix4x4 matrix, ref int submesh)
    {
        if (projectedEffect?.Map is not Map map || mesh == null)
            return true;
        var bounds = mesh.bounds;
        var size = bounds.extents;
        float x = Mathf.Abs(matrix.m00) * size.x + Mathf.Abs(matrix.m02) * size.z;
        float z = Mathf.Abs(matrix.m20) * size.x + Mathf.Abs(matrix.m22) * size.z;
        if (projectedEffect is Mote && Mathf.Max(x, z) <= 2f)
            return true;
        var center = matrix.MultiplyPoint3x4(bounds.center);
        var bands = ABBands.CompOf(map);
        if (bands?.Banded != true || Find.CameraDriver == null)
            return false;
        int view = ABBandView.CurrentBand(map);
        int source = bands.BandOf(projectedEffect.Position);
        if (view <= source || view >= bands.bandCount || !float.IsFinite(x) || !float.IsFinite(z))
            return false;
        int left = Mathf.FloorToInt(center.x - x), bottom = Mathf.FloorToInt(center.z - z);
        var cells = new CellRect(left, bottom, Mathf.CeilToInt(center.x + x) - left, Mathf.CeilToInt(center.z + z) - bottom)
            .ClipInsideRect(Find.CameraDriver.CurrentViewRect).ClipInsideRect(bands.RectOfBand(view));
        moteWindows.Clear();
        foreach (var upper in cells)
        {
            var lower = bands.Translate(upper, source);
            if (!upper.Fogged(map) && !lower.Fogged(map) && ColumnOpen(map, bands, upper, view, source))
                moteWindows.Add(upper, upper);
        }
        if (moteWindows.Count == 0)
            return false;
        var buffers = map.GetComponent<GlassDrawBuffers>();
        if (buffers == null)
            return false;
        buffers.Begin(moteWindows, cells, matrix.m13 * (1f - GlassFootprint.DepthScale));
        var clipped = buffers.Clip(mesh, matrix, submesh);
        if (clipped == null)
            return false;
        mesh = clipped;
        matrix = Matrix4x4.identity;
        submesh = 0;
        return true;
    }

    internal static bool VisibleRealtimeBelow(Map map, ABBandMap bands, IntVec3 upper,
        out IntVec3 below, out int drop, Thing thing)
    {
        bool native = ABBands.TryResolveVisibleBelow(map, bands, upper, out below, out drop);
        if (!Enabled || thing is not (Mote or OrbitalStrike))
            return native;

        var actual = thing.DrawPos.ToIntVec3();
        int view = bands.BandOf(upper);
        int source = bands.BandOf(actual);
        if (source >= view || !actual.InBounds(map) || bands.InGutter(actual) || actual.Fogged(map) ||
            upper.Fogged(map) || bands.Translate(actual, view) != upper || !ColumnOpen(map, bands, upper, view, source))
            return false;
        if (native && below == actual)
            return true;

        // Native realtime effects may occupy open air above the terrain used for projection.
        below = actual;
        drop = (view - source) * bands.Slot;
        return true;
    }

    private static void DrawFromBelow(Map map)
    {
        if (!moving.TryGetValue(map, out var shots) || ABBands.CompOf(map) is not { Banded: true } bands)
            return;
        int view = ABBandView.CurrentBand(map);
        for (int i = shots.Count - 1; i >= 0; i--)
        {
            if (!shots[i].TryGetTarget(out var shot) || !shot.Spawned || shot.Map != map)
            {
                shots.RemoveAt(i);
                continue;
            }

            if (!Enabled || view < 0 ||
                bands.BandOf(shot.Position) <= view || shot.Position.Fogged(map))
                continue;
            var raw = shot.DrawPos;
            var cell = raw.ToIntVec3();
            int source = bands.BandOf(cell);
            if (source > view && cell.InBounds(map) && !bands.InGutter(cell) && ColumnOpen(map, bands, cell, source, view))
            {
                raw.z += (view - source) * bands.Slot;
                if (!Find.CameraDriver.CurrentViewRect.Contains(raw.ToIntVec3()))
                    continue;
                try { drawNative(shot, raw); }
                catch (Exception error)
                {
                    Log.WarningOnce("[AASB2 Extended] Projected projectile draw failed: " + error.GetBaseException().Message, 30519501);
                    shots.RemoveAt(i);
                }
            }
        }
    }

    private static void Begin(Thing __0, Vector3 __1, out (float drop, float raw) __state)
    {
        __state = relay;
        float raw = __0.DrawPos.z;
        relay = (__1.z - raw, raw);
    }

    private static void End((float drop, float raw) __state) => relay = __state;

    // The existing realtime pass already supplies these coordinates. A native draw may
    // use either the projected argument or its own world position when building a matrix.
    internal static void Project(ref Matrix4x4 matrix)
    {
        float drop = Drop;
        float raw = relay.drop != 0f ? relay.raw : ABBelowDynamicDraw.RealtimeRawZ;
        if (!spanProjected && drop != 0f && Enabled &&
            (projectedEffect is OrbitalStrike || Mathf.Abs(matrix.m23 - raw) <= 8f))
            matrix.m23 += drop;
    }

    internal static void SubmitSpan(Thing thing, Vector3 start, Vector3 tip, Mesh mesh, Matrix4x4 matrix,
        Material material, int layer, Action<Mesh, Matrix4x4, Material, int> submit)
    {
        if (!ProjectSpan(thing, start, tip, ref matrix))
            return;
        bool previous = spanProjected;
        spanProjected = true;
        try { submit(mesh, matrix, material, layer); }
        finally { spanProjected = previous; }
    }

    private static bool ProjectSpan(Thing thing, Vector3 start, Vector3 tip, ref Matrix4x4 matrix)
    {
        if (!Enabled || Drop == 0f)
            return AllowUnprojectedEffect(thing);
        var drawn = tip;
        drawn.z += Drop;
        var visible = Endpoint(thing, drawn, start);
        if (Mathf.Abs(visible.x - start.x) > 0.01f || Mathf.Abs(visible.z - start.z - Drop) > 0.01f)
            return false;
        matrix.m23 += Drop;
        return true;
    }

    internal static Vector3 Endpoint(Thing thing, Vector3 drawn, Vector3 world)
    {
        if (Drop == 0f || !Enabled)
            return world;

        var raw = thing.DrawPos;
        var map = thing.Map;
        var bands = ABBands.CompOf(map);
        if (bands?.Banded != true)
            return world;
        int source = bands.BandOf(raw.ToIntVec3());
        int view = bands.BandOf(drawn.ToIntVec3());
        var delta = world - raw;
        int steps = Mathf.CeilToInt(Mathf.Max(Mathf.Abs(delta.x), Mathf.Abs(delta.z)));
        if (source != view && steps > 0)
        {
            // Use the nearest visible run starting at the submitting thing.
            // Raw world endpoints are never relocated in the simulation.
            int upper = Math.Max(source, view);
            int lower = Math.Min(source, view);
            for (int step = 1; step <= steps; step++)
            {
                var point = raw + delta * ((float)step / steps);
                var cell = point.ToIntVec3();
                if (cell.InBounds(map) && bands.BandOf(cell) == source && !bands.InGutter(cell) &&
                    !cell.Fogged(map) && ColumnOpen(map, bands, bands.Translate(cell, upper), upper, lower))
                    continue;
                world = raw + delta * ((float)(step - 1) / steps);
                break;
            }
        }
        world.z += drawn.z - raw.z;
        return world;
    }
}
