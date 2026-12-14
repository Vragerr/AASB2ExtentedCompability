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

internal static class BandPlanarArea
{
    private record Scope(Verb Verb, ABBandMap Bands, IntVec3 Origin, int Floor, float Range, IntVec3 Contact, IntVec3 Heading, IntVec3 PathOrigin, Vector3 Source, Vector3 Entrance)
    {
        internal List<IntVec3> PreparedArea;
    }
    [ThreadStatic] private static Scope active;
    private static MethodInfo shot, area;
    private static bool nativeBeam;
    private static Func<Verb, int> shotsPerBurst;
    private static readonly AccessTools.FieldRef<Verb_ShootBeam, Effecter> BeamEnd =
        AccessTools.FieldRefAccess<Verb_ShootBeam, Effecter>("endEffecter");
    private static readonly AccessTools.FieldRef<Verb_ShootBeam, Vector3> BeamTarget =
        AccessTools.FieldRefAccess<Verb_ShootBeam, Vector3>("initialTargetPosition");

    internal static void Install()
    {
        InstallNativeBeam();
        InstallLocalShooterFootprint();
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".planar-area");
        var spray = AccessTools.Field(typeof(ThingDefOf), nameof(ThingDefOf.IncineratorSpray));
        foreach (var type in GenTypes.AllSubclasses(typeof(Verb)))
        {
            var candidateArea = AccessTools.DeclaredMethod(type, "AffectedCells", new[] { typeof(LocalTargetInfo) });
            if (candidateArea?.ReturnType != typeof(List<IntVec3>))
                continue;
            var candidateShot = AccessTools.DeclaredMethod(type, "TryCastShot", Type.EmptyTypes);
            if (candidateShot?.GetMethodBody() == null)
                continue;
            try
            {
                var body = PatchProcessor.GetOriginalInstructions(candidateShot);
                if (!body.Any(op => op.LoadsField(spray)) || body.Count(op => op.Calls(candidateArea)) != 1 ||
                    body.Count(op => op.operand is MethodInfo method && method.DeclaringType == typeof(GenExplosion) &&
                        method.Name == nameof(GenExplosion.DoExplosion)) != 1)
                    continue;
                var predicate = PatchProcessor.GetOriginalInstructions(candidateArea)
                    .Select(op => op.operand).OfType<MethodInfo>().Distinct().Single(method => method.DeclaringType == type &&
                        method.ReturnType == typeof(bool) && method.GetParameters().FirstOrDefault()?.ParameterType == typeof(IntVec3));
                harmony.Patch(predicate, prefix: Hook(nameof(CheckCell)), transpiler: Hook(nameof(LocalGeometry)));
                harmony.Patch(candidateArea, prefix: Hook(nameof(BeginArea)), postfix: Hook(nameof(KeepAreaOnFloor)),
                    transpiler: Hook(nameof(LocalGeometry)), finalizer: Hook(nameof(Restore)));
                var preview = AccessTools.DeclaredMethod(type, nameof(Verb.DrawHighlight));
                if (preview != null)
                    harmony.Patch(preview, prefix: Hook(nameof(BeginPreview)), transpiler: Hook(nameof(LocalGeometry)),
                        finalizer: Hook(nameof(Restore)));
                harmony.Patch(candidateShot, prefix: Hook(nameof(BeginSprayShot)), transpiler: Hook(nameof(LocalGeometry)),
                    finalizer: Hook(nameof(Restore)));
                shot = candidateShot;
                area = candidateArea;
                InstallSingleShotFuel();
                return;
            }
            catch (Exception error)
            {
                harmony.UnpatchAll(harmony.Id);
                IntegrationStatus.NoteFailure("Directed weapon", "native spray area", error);
            }
        }
    }

    private static void InstallNativeBeam()
    {
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".planar-beam");
        var beam = typeof(Verb_ShootBeam);
        var spray = typeof(Verb_ArcSprayIncinerator);
        try
        {
            void ScopeMethod(Type type, string name, string begin) =>
                harmony.Patch(AccessTools.DeclaredMethod(type, name), prefix: Hook(begin),
                    transpiler: Hook(nameof(LocalGeometry)), finalizer: Hook(nameof(Restore)));
            foreach (var type in new[] { beam, spray })
            {
                ScopeMethod(type, nameof(Verb.WarmupComplete), nameof(BeginWarmup));
                ScopeMethod(type, "TryCastShot", nameof(ContinueBeam));
            }
            ScopeMethod(beam, nameof(Verb.BurstingTick), nameof(ContinueBeam));
            ScopeMethod(beam, nameof(Verb.DrawHighlight), nameof(BeginPreview));
            foreach (var name in new[] { "CalculatePath", "TryGetHitCell", "HitCell", "ApplyDamage" })
                harmony.Patch(AccessTools.DeclaredMethod(beam, name), transpiler: Hook(nameof(LocalGeometry)));
            harmony.Patch(AccessTools.DeclaredMethod(beam, "HitCell"), prefix: Hook(nameof(CheckDamageCell)));
            harmony.Patch(AccessTools.DeclaredMethod(beam, "TryGetHitCell"), prefix: Hook(nameof(CheckHitLine)));
            harmony.Patch(AccessTools.DeclaredMethod(beam, "TryCastShot"), transpiler: Hook(nameof(CommitBeamResourcesAtContact)));
            nativeBeam = true;
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Directed weapon", "native beam phases", error);
        }
    }

    private static bool IsNativeBeam(Verb verb)
    {
        if (!nativeBeam || verb is not Verb_ShootBeam)
            return false;
        var type = verb.GetType();
        return type == typeof(Verb_ShootBeam) || type == typeof(Verb_ArcSprayIncinerator);
    }

    internal static bool Supports(Verb verb) => IsNativeBeam(verb) || shot != null &&
        shot.DeclaringType.IsAssignableFrom(verb.GetType()) && AccessTools.Method(verb.GetType(), shot.Name) == shot &&
        AccessTools.Method(verb.GetType(), area.Name, new[] { typeof(LocalTargetInfo) }) == area;

    private static bool BeginWarmup(Verb __instance, out Scope __state)
    {
        if (BeginShot(__instance, out __state))
            return true;
        __instance.Reset();
        return false;
    }

    private static bool ContinueBeam(Verb_ShootBeam __instance, out Scope __state)
    {
        __state = active;
        var initial = BeamTarget(__instance).ToIntVec3();
        if (TargetFloorIsStable(__instance) && Begin(__instance, (LocalTargetInfo)initial, out __state))
            return true;
        BeamEnd(__instance)?.Cleanup();
        BeamEnd(__instance) = null;
        __instance.Reset();
        return false;
    }

    private static bool TargetFloorIsStable(Verb_ShootBeam verb) =>
        ABBands.CompOf(verb.Caster?.Map) is not { Banded: true } bands || !verb.CurrentTarget.IsValid ||
        bands.BandOf(verb.CurrentTarget.Cell) == bands.BandOf(BeamTarget(verb).ToIntVec3());

    private static bool CheckDamageCell(IntVec3 __0) => OnFloor(__0);

    private static bool CheckHitLine(IntVec3 source, IntVec3 targetCell, ref IntVec3 hitCell, ref bool __result)
    {
        if ((OnFloor(source) || source == active?.Origin) && OnFloor(targetCell))
            return true;
        hitCell = IntVec3.Invalid;
        __result = false;
        return false;
    }

    private static HarmonyMethod Hook(string method) => new(typeof(BandPlanarArea), method);

    internal static bool CanStart(Verb verb, LocalTargetInfo target)
    {
        bool supported = Begin(verb, target, out var previous);
        active = previous;
        return supported;
    }

    private static bool BeginPreview(Verb __instance, LocalTargetInfo __0, out Scope __state) => Begin(__instance, __0, out __state);
    private static bool BeginShot(Verb __instance, out Scope __state) => Begin(__instance, __instance.CurrentTarget, out __state);

    private static bool BeginSprayShot(Verb __instance, out Scope __state)
    {
        if (!BeginShot(__instance, out __state))
            return false;
        if (active is not { } scope || scope.Verb != __instance)
            return true;
        scope.PreparedArea = (List<IntVec3>)area.Invoke(__instance, new object[] { __instance.CurrentTarget });
        return scope.PreparedArea is { Count: > 0 };
    }
    private static bool BeginArea(Verb __instance, LocalTargetInfo __0, ref List<IntVec3> __result, out Scope __state)
    {
        if (Begin(__instance, __0, out __state))
        {
            if (active?.PreparedArea is not { } prepared || __0 != __instance.CurrentTarget)
                return true;
            __result = prepared;
            return false;
        }
        __result = new List<IntVec3>();
        return false;
    }

    private static bool Begin(Verb verb, LocalTargetInfo target, out Scope previous)
    {
        previous = active;
        if (previous?.Verb == verb)
            return true;
        active = null;
        if (verb.Caster is not { Map: { } map } caster || !target.IsValid || ABBands.CompOf(map) is not { Banded: true } bands ||
            bands.BandOf(caster.Position) == bands.BandOf(target.Cell))
            return true;
        if (!Supports(verb) || !ABCombatV2.TrySolve(verb, caster.Position, target,
                out var solution, out var source, out _) || solution.overhead || !solution.opening.IsValid ||
            !BandDraw.ColumnOpen(map, bands, solution.opening, Math.Max(solution.rootBand, solution.targetBand),
                Math.Min(solution.rootBand, solution.targetBand)))
            return false;
        var origin = bands.Translate(solution.opening, solution.targetBand);
        var range = verb.EffectiveRange - (solution.distance - origin.DistanceTo(target.Cell));
        if (range <= 0f)
            return false;
        var contact = origin;
        var heading = IntVec3.Zero;
        if (origin == target.Cell)
        {
            // AASB2 prefers the opening directly above a lower target.
            // Keep the selected cell and use the incoming leg to orient the native area.
            var incoming = bands.Translate(solution.opening, solution.rootBand) - source;
            heading = new IntVec3(Math.Sign(incoming.x), 0, Math.Sign(incoming.z));
            origin -= heading;
            if (heading == IntVec3.Zero || !bands.RectOfBand(solution.targetBand).Contains(origin))
                return false;
        }
        var entrance = bands.Translate(solution.opening, solution.rootBand).ToVector3Shifted().Yto0();
        var muzzle = source.ToVector3Shifted().Yto0();
        var direction = (target.Cell - origin).ToVector3().normalized;
        float incomingLength = (entrance - muzzle).MagnitudeHorizontal();
        var pathOrigin = incomingLength > 1f
            ? (contact.ToVector3Shifted() - direction * incomingLength).ToIntVec3()
            : origin;
        active = new(verb, bands, origin, solution.targetBand, range, contact, heading, pathOrigin, muzzle, entrance);
        return true;
    }

    private static void Restore(Scope __state) => active = __state;

    private static bool OnFloor(IntVec3 cell) => active is not { } scope ||
        scope.Bands.RectOfBand(scope.Floor).Contains(cell) && !scope.Bands.InGutter(cell) &&
        (scope.Verb.GetType() == typeof(Verb_ShootBeam) ||
        (cell.x - scope.Contact.x) * scope.Heading.x + (cell.z - scope.Contact.z) * scope.Heading.z >= 0);

    private static bool CheckCell(IntVec3 __0, ref bool __result)
    {
        if (OnFloor(__0))
            return true;
        __result = false;
        return false;
    }

    private static void KeepAreaOnFloor(List<IntVec3> __result)
    {
        if (active != null)
            __result?.RemoveAll(cell => !OnFloor(cell));
    }

    private static IEnumerable<CodeInstruction> LocalGeometry(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var position = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Position));
        var draw = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawPos));
        var range = AccessTools.Field(typeof(VerbProperties), nameof(VerbProperties.range));
        var makeOverlay = AccessTools.DeclaredMethod(typeof(MoteMaker), nameof(MoteMaker.MakeInteractionOverlay),
            new[] { typeof(ThingDef), typeof(TargetInfo), typeof(TargetInfo) });
        var spawn = AccessTools.DeclaredMethod(typeof(GenSpawn), nameof(GenSpawn.Spawn),
            new[] { typeof(ThingDef), typeof(IntVec3), typeof(Map), typeof(WipeMode) });
        var updateTargets = AccessTools.DeclaredMethod(typeof(MoteDualAttached), nameof(MoteDualAttached.UpdateTargets));
        var add = AccessTools.DeclaredMethod(typeof(IncineratorSpray), nameof(IncineratorSpray.Add));
        var target = AccessTools.DeclaredMethod(typeof(TargetInfo), "op_Implicit", new[] { typeof(Thing) });
        var shootLine = AccessTools.DeclaredMethod(typeof(Verb), nameof(Verb.TryFindShootLineFromTo));
        var fieldEdges = AccessTools.DeclaredMethod(typeof(GenDraw), nameof(GenDraw.DrawFieldEdges),
            new[] { typeof(List<IntVec3>), typeof(Color), typeof(float?), typeof(HashSet<IntVec3>), typeof(int) });
        var fieldEdgesPlain = AccessTools.DeclaredMethod(typeof(GenDraw), nameof(GenDraw.DrawFieldEdges),
            new[] { typeof(List<IntVec3>), typeof(int) });
        var interpolation = AccessTools.PropertyGetter(typeof(Verb_ShootBeam), nameof(Verb_ShootBeam.InterpolatedPosition));
        var distance = AccessTools.DeclaredMethod(typeof(IntVec3Utility), nameof(IntVec3Utility.DistanceTo),
            new[] { typeof(IntVec3), typeof(IntVec3) });
        bool drawing = original.Name == nameof(Verb.BurstingTick);
        bool emitsSpray = original.Name == "TryCastShot" && original.DeclaringType != typeof(Verb_ShootBeam);
        var sight = AccessTools.DeclaredMethod(typeof(GenSight), nameof(GenSight.LastPointOnLineOfSight),
            new[] { typeof(IntVec3), typeof(IntVec3), typeof(Func<IntVec3, bool>), typeof(bool) });
        var body = instructions.ToList();
        foreach (var op in body)
        {
            string replacement = op.Calls(position) ? (original.Name == "CalculatePath" ? nameof(PathPosition) :
                original.Name == nameof(Verb.BurstingTick) ? nameof(ImpactPosition) : nameof(LocalPosition)) :
                op.Calls(draw) ? nameof(LocalDrawPosition) :
                op.LoadsField(range) ? nameof(LocalRange) : op.Calls(add) ? nameof(AddMotion) :
                op.Calls(updateTargets) ? nameof(UpdateBeamTargets) :
                op.Calls(makeOverlay) && original.Name == nameof(Verb.WarmupComplete) ? nameof(CreateBeamOverlay) :
                op.Calls(makeOverlay) && emitsSpray ? nameof(CreateSprayOverlay) :
                op.Calls(spawn) && emitsSpray ? nameof(SpawnSprayer) :
                op.Calls(target) ? nameof(LocalTarget) : op.Calls(sight) ? nameof(LocalSight) :
                op.Calls(shootLine) ? nameof(LocalShootLine) :
                op.Calls(fieldEdges) ? nameof(DrawReceivingEdges) :
                op.Calls(fieldEdgesPlain) ? nameof(DrawReceivingEdgesPlain) :
                drawing && op.Calls(interpolation) ? nameof(VisibleBeamTip) :
                original.Name == "TryGetHitCell" && op.Calls(distance) ? nameof(FullBeamDistance) : null;
            if (replacement != null)
                NativePatchContract.Replace(body, op, AccessTools.DeclaredMethod(typeof(BandPlanarArea), replacement));
        }
        return body;
    }

    private static IEnumerable<CodeInstruction> CommitBeamResourcesAtContact(IEnumerable<CodeInstruction> instructions)
    {
        var changed = NativePatchContract.ReplaceCall(instructions, typeof(BandPlanarArea),
            AccessTools.DeclaredMethod(typeof(CompChangeableProjectile), nameof(CompChangeableProjectile.Notify_ProjectileLaunched)),
            nameof(NotifyLocalProjectileLaunch));
        changed = NativePatchContract.ReplaceCall(changed, typeof(BandPlanarArea),
            AccessTools.DeclaredMethod(typeof(CompApparelVerbOwner), nameof(CompApparelVerbOwner.UsedOnce)),
            nameof(NotifyLocalUse));
        var body = changed.ToList();
        var hit = AccessTools.DeclaredMethod(typeof(Verb_ShootBeam), "HitCell");
        var calls = body.Where(op => op.Calls(hit)).ToArray();
        NativePatchContract.Require(hit, calls.Length == 2, "Primary beam contact and neighbor damage");
        NativePatchContract.Replace(body, calls[0], AccessTools.DeclaredMethod(typeof(BandPlanarArea), nameof(CommitBeamHit)));
        return body;
    }

    private static void NotifyLocalProjectileLaunch(CompChangeableProjectile comp)
    {
        if (active == null)
            comp.Notify_ProjectileLaunched();
    }

    private static void NotifyLocalUse(CompApparelVerbOwner comp)
    {
        if (active == null)
            comp.UsedOnce();
    }

    private static readonly Action<Verb_ShootBeam, IntVec3, IntVec3, float> BeamHit =
        AccessTools.DeclaredMethod(typeof(Verb_ShootBeam), "HitCell")
            .CreateDelegate<Action<Verb_ShootBeam, IntVec3, IntVec3, float>>();

    private static void CommitBeamHit(Verb_ShootBeam verb, IntVec3 cell, IntVec3 source, float damageFactor)
    {
        if (active?.Verb == verb && OnFloor(cell) && verb.EquipmentSource is { } equipment)
        {
            equipment.GetComp<CompChangeableProjectile>()?.Notify_ProjectileLaunched();
            equipment.GetComp<CompApparelReloadable>()?.UsedOnce();
        }
        BeamHit(verb, cell, source, damageFactor);
    }
    private static void InstallSingleShotFuel()
    {
        try
        {
            shotsPerBurst = AccessTools.PropertyGetter(typeof(Verb), "ShotsPerBurst").CreateDelegate<Func<Verb, int>>();
            var burst = AccessTools.DeclaredMethod(typeof(Verb), "TryCastNextBurstShot");
            new Harmony(CompatibilityStatus.HarmonyId + ".planar-burst-fuel")
                .Patch(burst, transpiler: new HarmonyMethod(typeof(BandPlanarArea), nameof(KeepFuelOnFailedStart))
                    { priority = Priority.Last });
        }
        catch (Exception error)
        {
            IntegrationStatus.NoteFailure("Directed weapon", "single-shot burst fuel", error);
        }
    }

    private static IEnumerable<CodeInstruction> KeepFuelOnFailedStart(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var body = instructions.ToList();
        var cast = AccessTools.DeclaredMethod(typeof(Verb), "TryCastShot");
        var fuel = AccessTools.DeclaredField(typeof(VerbProperties), nameof(VerbProperties.consumeFuelPerBurst));
        var reads = body.Where(op => op.LoadsField(fuel)).ToArray();
        NativePatchContract.Require(cast, reads.Length == 2, "Native per-burst fuel reads");
        var attempt = body.Single(op => op.Calls(cast));
        var fired = generator.DeclareLocal(typeof(bool));
        body.InsertRange(body.IndexOf(attempt) + 1, new[]
        {
            new CodeInstruction(OpCodes.Dup), new CodeInstruction(OpCodes.Stloc, fired)
        });
        NativePatchContract.Replace(body, reads[0], AccessTools.DeclaredMethod(typeof(BandPlanarArea), nameof(AvailableBurstFuel)),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldloc, fired));
        return body;
    }

    private static float AvailableBurstFuel(VerbProperties properties, Verb verb, bool fired)
    {
        if (!fired && properties.consumeFuelPerBurst > 0f && shot.DeclaringType.IsInstanceOfType(verb) &&
            Supports(verb) && shotsPerBurst(verb) == 1 &&
            verb.Caster is { Map: { } map } caster && verb.CurrentTarget.IsValid &&
            ABBands.CompOf(map) is { Banded: true } bands &&
            bands.BandOf(caster.Position) != bands.BandOf(verb.CurrentTarget.Cell))
            return 0f;
        return properties.consumeFuelPerBurst;
    }

    private static void InstallLocalShooterFootprint()
    {
        try
        {
            var shootLine = AccessTools.DeclaredMethod(typeof(Verb), nameof(Verb.TryFindShootLineFromTo));
            new Harmony(CompatibilityStatus.HarmonyId + ".planar-shoot-source")
                .Patch(shootLine, transpiler: Hook(nameof(LocalShooterFootprint)));
        }
        catch (Exception error)
        {
            IntegrationStatus.NoteFailure("Directed weapon", "projected building shoot source", error);
        }
    }

    private static IEnumerable<CodeInstruction> LocalShooterFootprint(IEnumerable<CodeInstruction> instructions)
    {
        var occupied = AccessTools.DeclaredMethod(typeof(GenAdj), nameof(GenAdj.OccupiedRect), new[] { typeof(Thing) });
        var caster = AccessTools.DeclaredField(typeof(Verb), "caster");
        var body = instructions.ToList();
        var site = Enumerable.Range(1, body.Count - 1).Single(index =>
            body[index].Calls(occupied) && body[index - 1].LoadsField(caster));
        NativePatchContract.Replace(body, body[site], AccessTools.DeclaredMethod(typeof(BandPlanarArea), nameof(ShooterFootprint)),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_1));
        return body;
    }

    private static CellRect ShooterFootprint(Thing caster, IntVec3 root) =>
        active is { } scope && scope.Verb.Caster == caster && (scope.Origin == root || scope.Contact == root)
            ? CellRect.SingleCell(root)
            : caster.OccupiedRect();

    private static IntVec3 LocalPosition(Thing thing) => active?.Verb.Caster == thing ? active.Origin : thing.Position;
    private static IntVec3 PathPosition(Thing thing) => active?.Verb.Caster == thing ? active.PathOrigin : thing.Position;
    private static IntVec3 ImpactPosition(Thing thing) => active?.Verb.Caster == thing ? active.Contact : thing.Position;
    private static Vector3 LocalDrawPosition(Thing thing) => active?.Verb.Caster == thing ? active.PathOrigin.ToVector3Shifted() : thing.DrawPos;
    private static float LocalRange(VerbProperties props) => active?.Range ?? props.range;
    private static TargetInfo LocalTarget(Thing thing) => active?.Verb.Caster == thing ?
        new TargetInfo(BeamDrawOnSource(active) ? active.Source.ToIntVec3() : active.Contact, thing.Map) : new TargetInfo(thing);
    private static bool LocalShootLine(Verb verb, IntVec3 root, LocalTargetInfo target, out ShootLine line, bool ignoreRange)
    {
        if (active is { } scope && scope.Verb == verb)
        {
            // The original AASB2 solver already admitted the full route in Begin.
            // Cover on the receiving leg is still evaluated by the native shoot line.
            root = scope.Contact;
            if (target.Cell == root)
            {
                line = new ShootLine(root, root);
                return true;
            }
            ignoreRange = true;
        }
        return verb.TryFindShootLineFromTo(root, target, out line, ignoreRange);
    }

    private static void DrawReceivingEdgesPlain(List<IntVec3> cells, int queue) =>
        DrawReceivingEdges(cells, Color.white, null, null, queue);

    private static void DrawReceivingEdges(List<IntVec3> cells, Color color, float? altitude,
        HashSet<IntVec3> ignored, int queue)
    {
        if (active is not { } scope || Find.CurrentMap is not Map map)
        {
            GenDraw.DrawFieldEdges(cells, color, altitude, ignored, queue);
            return;
        }
        int view = ABBandView.CurrentBand(map);
        if (view < 0 || view == scope.Floor)
        {
            GenDraw.DrawFieldEdges(cells, color, altitude, ignored, queue);
            return;
        }
        var visible = LiftPreviewCells(cells, map, scope.Bands, scope.Floor, view);
        if (visible.Count != 0)
            GenDraw.DrawFieldEdges(visible, color, altitude, ignored == null ? null :
                new HashSet<IntVec3>(LiftPreviewCells(ignored, map, scope.Bands, scope.Floor, view)), queue);
    }

    private static List<IntVec3> LiftPreviewCells(ICollection<IntVec3> cells, Map map, ABBandMap bands, int receiver, int view)
    {
        var visible = new List<IntVec3>(cells.Count);
        foreach (var cell in cells)
            if (bands.BandOf(cell) == receiver && ABRangeOverlay.TryLiftCell(map, bands, view, cell, out var lifted))
                visible.Add(lifted);
        return visible;
    }

    private static IntVec3 LocalSight(IntVec3 start, IntVec3 stop, Func<IntVec3, bool> validator, bool skipFirst)
    {
        if (active is not { } scope)
            return GenSight.LastPointOnLineOfSight(start, stop, validator, skipFirst);
        if (scope.PreparedArea != null && start == scope.PathOrigin)
        {
            // The sprayer uses this same endpoint for both the motion and its maintained Effecter.
            start = scope.Contact;
            var center = start.ToVector3Shifted();
            stop = (center + Vector3.ClampMagnitude(stop.ToVector3Shifted() - center, scope.Range)).ToIntVec3();
            return GenSight.LastPointOnLineOfSight(start, stop,
                cell => OnFloor(cell) && (validator == null || validator(cell)), false) is { IsValid: true } end
                ? end : scope.Contact;
        }
        else if (start == scope.Contact && start == stop)
            skipFirst = false;
        return GenSight.LastPointOnLineOfSight(start, stop,
            cell => OnFloor(cell) && (validator == null || validator(cell)), skipFirst);
    }

    private static float FullBeamDistance(IntVec3 cell, IntVec3 source) => cell.DistanceTo(source) +
        (active is { } scope ? scope.Verb.EffectiveRange - scope.Range : 0f);

    private static Vector3 VisibleBeamTip(Verb_ShootBeam verb)
    {
        var tip = verb.InterpolatedPosition;
        if (OnFloor(tip.ToIntVec3()) || active is not { } scope)
            return tip;
        var edge = LocalSight(scope.Origin, tip.ToIntVec3(), null, true);
        return (edge.IsValid ? edge : scope.Origin).ToVector3Shifted();
    }

    private static bool BeamDrawOnSource(Scope scope) => scope.Heading != IntVec3.Zero &&
        (scope.Entrance - scope.Source).MagnitudeHorizontalSquared() > 0.01f;

    private static MoteDualAttached CreateBeamOverlay(ThingDef def, TargetInfo a, TargetInfo b)
    {
        if (active is { } scope && BeamDrawOnSource(scope))
            b = new TargetInfo(SourceBeamTip(scope, b.Cell.ToVector3Shifted()).ToIntVec3(), b.Map);
        return MoteMaker.MakeInteractionOverlay(def, a, b);
    }

    private static void UpdateBeamTargets(MoteDualAttached mote, TargetInfo a, TargetInfo b,
        Vector3 offsetA, Vector3 offsetB)
    {
        if (active is { } scope)
        {
            var start = scope.Contact.ToVector3Shifted();
            var end = b.Cell.ToVector3Shifted() + offsetB;
            var leg = (end - start).Yto0();
            if (BeamDrawOnSource(scope))
            {
                start = scope.Source;
                end = SourceBeamTip(scope, ((Verb_ShootBeam)scope.Verb).InterpolatedPosition);
                leg = end - start;
                offsetA = leg.normalized * scope.Verb.verbProps.beamStartOffset;
                b = new TargetInfo(end.ToIntVec3(), b.Map);
                offsetB = end - b.Cell.ToVector3Shifted();
            }
            var cell = start.ToIntVec3();
            a = new TargetInfo(cell, a.Map);
            offsetA = start - cell.ToVector3Shifted() + Vector3.ClampMagnitude(offsetA, leg.MagnitudeHorizontal() * 0.5f);
        }
        mote.UpdateTargets(a, b, offsetA, offsetB);
    }

    private static Vector3 SourceBeamTip(Scope scope, Vector3 receivingTip)
    {
        if (!scope.Bands.RectOfBand(scope.Floor).Contains(receivingTip.ToIntVec3()))
            return scope.Entrance;
        var tip = scope.Entrance + (receivingTip - scope.Contact.ToVector3Shifted()).Yto0();
        var cell = tip.ToIntVec3();
        var map = scope.Verb.Caster.Map;
        var source = scope.Source.ToIntVec3();
        var floor = scope.Bands.RectOfBand(scope.Bands.BandOf(source));
        var hit = GenSight.LastPointOnLineOfSight(source, cell,
            point => floor.Contains(point) && point.CanBeSeenOverFast(map), true);
        return !hit.IsValid ? scope.Entrance : hit == cell ? tip : hit.ToVector3Shifted().Yto0();
    }

    private static Thing SpawnSprayer(ThingDef def, IntVec3 cell, Map map, WipeMode wipe) =>
        GenSpawn.Spawn(def, active is { } scope && def == ThingDefOf.IncineratorSpray ? scope.Contact : cell, map, wipe);

    private static MoteDualAttached CreateSprayOverlay(ThingDef def, TargetInfo a, TargetInfo b)
    {
        if (active is { } scope)
        {
            var end = b.Cell.ToVector3Shifted().Yto0();
            if (UseIncomingSpray(scope, end))
            {
                a = new TargetInfo(scope.Source.ToIntVec3(), a.Map);
                b = new TargetInfo(scope.Entrance.ToIntVec3(), b.Map);
            }
            else
                a = new TargetInfo(scope.Contact, a.Map);
        }
        return MoteMaker.MakeInteractionOverlay(def, a, b);
    }

    private static bool UseIncomingSpray(Scope scope, Vector3 end)
    {
        var leg = end - scope.Contact.ToVector3Shifted().Yto0();
        return scope.PreparedArea != null && (scope.Entrance - scope.Source).MagnitudeHorizontalSquared() > 0.01f ||
            !OnFloor(end.ToIntVec3()) || leg.MagnitudeHorizontalSquared() < 0.01f ||
            scope.Heading != IntVec3.Zero && Vector3.Dot(leg, scope.Heading.ToVector3()) <= 0.01f;
    }

    private static void AddMotion(IncineratorSpray sprayer, IncineratorProjectileMotion motion)
    {
        if (active is not { } scope)
        {
            sprayer.Add(motion);
            return;
        }

        var start = scope.Contact.ToVector3Shifted().Yto0();
        var end = motion.worldTarget.Yto0();
        if (scope.PreparedArea == null)
        {
            var limited = start + Vector3.ClampMagnitude(end - start, scope.Range);
            var cell = LocalSight(scope.Contact, limited.ToIntVec3(), point =>
                point.InBounds(sprayer.Map) && point.CanBeSeenOverFast(sprayer.Map), true);
            end = !cell.IsValid ? start : cell == limited.ToIntVec3() ? limited : cell.ToVector3Shifted().Yto0();
        }
        else
        {
            // The native heavy sprayer passes a cell corner, while the Effecter uses its center.
            end = motion.worldTarget.ToIntVec3().ToVector3Shifted().Yto0();
        }

        var visualOrigin = scope.PathOrigin.ToVector3Shifted().Yto0();
        var nativeHeading = (motion.worldTarget - visualOrigin).Yto0().normalized;
        float barrel = Math.Max(0f, Vector3.Dot(motion.worldSource - visualOrigin, nativeHeading));
        float incoming = (scope.Entrance - scope.Source).MagnitudeHorizontal();
        if (UseIncomingSpray(scope, end))
        {
            start = scope.Source;
            // Area-first sprays already stage their native effects at the receiving end.
            // Their independent stream follows the visible approach to the aperture.
            end = scope.PreparedArea != null ? scope.Entrance : SourceBeamTip(scope, motion.worldTarget);
        }
        else
        {
            barrel = Math.Max(0f, barrel - incoming);
        }

        var leg = end - start;
        if (leg.MagnitudeHorizontalSquared() < 0.01f)
        {
            motion.mote?.Destroy();
            return;
        }

        var direction = leg.normalized;
        motion.worldSource = start + direction * Math.Min(barrel, leg.MagnitudeHorizontal() * 0.5f);
        motion.worldTarget = end;
        motion.moveVector = direction;
        motion.lifespanTicks = Math.Max(1, motion.lifespanTicks);
        var a = motion.worldSource.ToIntVec3();
        var tail = motion.worldSource - direction * 2f;
        var b = tail.ToIntVec3();
        if (motion.mote is { } mote)
        {
            if (mote.Spawned && scope.Bands.BandOf(mote.Position) != scope.Bands.BandOf(a))
                mote.Position = a;
            mote.exactPosition.x = motion.worldSource.x;
            mote.exactPosition.z = motion.worldSource.z;
            mote.UpdateTargets(new TargetInfo(a, sprayer.Map), new TargetInfo(b, sprayer.Map),
                motion.worldSource - a.ToVector3Shifted(), tail - b.ToVector3Shifted());
        }
        sprayer.Add(motion);
    }
}
