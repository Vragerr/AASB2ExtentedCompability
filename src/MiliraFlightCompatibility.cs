using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace AASB2ExtendedCompatibility
{
    [StaticConstructorOnStartup]
    internal static class MiliraFlightCompatibility
    {
        internal const string Package = "ancot.milirarace";
        internal const string Owner = CompatibilityStatus.HarmonyId + ".milira-flight";
        internal static bool Ready { get; private set; }
        internal static bool Conflict { get; private set; }
        internal static bool EnabledAtStartup { get; }
        private static ShaftFlight shaft;
        private static ThingDef flyerDef;
        private static FieldInfo flightDistance;
        private static Func<Map, IntVec3, bool> validLanding;
        private static readonly Dictionary<Type, MethodInfo> flyerGetters = new();
        private static readonly ConditionalWeakTable<Thing, Flight> flights = new();
        [ThreadStatic] private static Flight casting;
        private static bool hasTrackedFlights;

        internal static bool HasPendingFlight(Thing flyer) => flights.TryGetValue(flyer, out _);

        private sealed class Flight
        {
            internal IntVec3 Opening;
            internal float Distance;
            internal Pawn Pawn;
            internal IntVec3 Destination;
            internal Vector3[] Route;
        }

        static MiliraFlightCompatibility()
        {
            EnabledAtStartup = CompatibilityStatus.FloorSettings?.EnableMiliraFlight == true;
            if (ModsConfig.IsActive(Package) && ModsConfig.IsActive("astryl.asabovesobelow2"))
                LongEventHandler.ExecuteWhenFinished(Install);
        }

        private static void Install()
        {
            var harmony = new Harmony(Owner);
            try
            {
                if (!BandCompatibility.PortsReady)
                    throw new InvalidOperationException("AASB2 band contracts are unavailable.");
                shaft = new ShaftFlight();
                var utility = AccessTools.TypeByName("Milira.MiliraFlyUtility");
                var flyer = utility?.Assembly.GetType("Milira.MiliraPawnFlyer");
                flyerDef = DefDatabase<ThingDef>.GetNamedSilentFail("Milira_PawnJumper");
                if (flyer == null || flyerDef?.thingClass != flyer || !typeof(Thing).IsAssignableFrom(flyer))
                    throw new TypeLoadException("Milira standard flyer");
                var test = Require(utility, "CanHitTargetFrom", typeof(bool), typeof(Pawn), typeof(IntVec3), typeof(LocalTargetInfo), typeof(float));
                var landing = Require(utility, "ValidJumpTarget", typeof(bool), typeof(Map), typeof(IntVec3));
                var launch = Require(utility, "DoJump", typeof(bool), typeof(Pawn), typeof(LocalTargetInfo),
                    typeof(CompApparelReloadable), typeof(VerbProperties), typeof(Ability), typeof(LocalTargetInfo), typeof(ThingDef));
                var create = Require(flyer, "MakeFlyer", flyer, typeof(ThingDef), typeof(Pawn), typeof(IntVec3),
                    typeof(EffecterDef), typeof(SoundDef), typeof(bool), typeof(Vector3?), typeof(Ability), typeof(LocalTargetInfo));
                var position = Require(flyer, "RecomputePosition", typeof(void));
                var expose = Require(flyer, nameof(Thing.ExposeData), typeof(void));
                flightDistance = AccessTools.DeclaredField(flyer, "flightDistance");
                var start = AccessTools.DeclaredField(flyer, "startVec");
                var dest = AccessTools.DeclaredField(flyer, "destCell");
                if (!test.IsStatic || !landing.IsStatic || !launch.IsStatic || !create.IsStatic ||
                    position.IsStatic || expose.IsStatic || flightDistance?.FieldType != typeof(float) || flightDistance.IsInitOnly ||
                    start?.FieldType != typeof(Vector3) || dest?.FieldType != typeof(IntVec3) ||
                    !PatchProcessor.GetOriginalInstructions(launch).Exists(op => op.Calls(create)) ||
                    !PatchProcessor.GetOriginalInstructions(expose).Exists(op => Equals(op.operand, start)) ||
                    !PatchProcessor.GetOriginalInstructions(expose).Exists(op => Equals(op.operand, dest)))
                    throw new InvalidOperationException("Milira flight or serialization contract changed.");
                validLanding = landing.CreateDelegate<Func<Map, IntVec3, bool>>();

                var casts = new List<MethodInfo>();
                foreach (string name in new[] { "Milira.Verb_CastAbilityMiliraFly", "Milira.Verb_CastMiliraFly" })
                {
                    var verb = utility.Assembly.GetType(name);
                    if (verb == null || !typeof(Verb).IsAssignableFrom(verb))
                        throw new TypeLoadException(name);
                    var cast = Require(verb, "TryCastShot", typeof(bool));
                    var getter = Require(verb, "get_JumpFlyerDef", typeof(ThingDef));
                    var body = PatchProcessor.GetOriginalInstructions(cast);
                    if (cast.IsStatic || getter.IsStatic || !body.Exists(op => op.Calls(launch)) ||
                        !body.Exists(op => op.Calls(getter)))
                        throw new InvalidOperationException("Milira cast entry point changed.");
                    casts.Add(cast);
                    flyerGetters.Add(verb, getter);
                }

                var methods = EnabledAtStartup ? new[] { test, launch, create, position, expose, casts[0], casts[1] } :
                    new[] { position, expose };
                foreach (var method in methods)
                {
                    var patches = Harmony.GetPatchInfo(method);
                    if (patches != null && (patches.Prefixes.Count > 0 || patches.Transpilers.Count > 0 || patches.Postfixes.Count > 0))
                    {
                        Conflict = true;
                        throw new InvalidOperationException("Another adapter patches " + method.DeclaringType?.Name + "." + method.Name);
                    }
                }

                harmony.Patch(position, transpiler: Hook(nameof(PatchPosition)));
                harmony.Patch(expose, postfix: Hook(nameof(SaveFlight)));
                // Keep the minimal recovery path for native flyers already present in a save.
                if (EnabledAtStartup)
                {
                    harmony.Patch(create, postfix: Hook(nameof(TrackFlight)));
                    harmony.Patch(launch, prefix: Hook(nameof(CheckNativeFlyer)));
                    foreach (var cast in casts)
                        harmony.Patch(cast, prefix: Hook(nameof(BeforeCast)), finalizer: Hook(nameof(AfterCast)));
                    harmony.Patch(test, prefix: Hook(nameof(CheckCrossFloor)));
                }
                foreach (var method in methods)
                    if (!IntegrationStatus.Registered(method, Owner))
                        throw new InvalidOperationException("Milira flight hooks did not all register.");
                Ready = true;
            }
            catch (Exception error)
            {
                harmony.UnpatchAll(Owner);
                IntegrationStatus.NoteFailure("Milira flight", "native flyer contract", error);
            }
        }

        private static MethodInfo Require(Type type, string name, Type result, params Type[] args)
        {
            var method = AccessTools.DeclaredMethod(type, name, args);
            if (method?.ReturnType != result)
                throw new MissingMethodException(type.FullName, name);
            return method;
        }

        private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(MiliraFlightCompatibility), name);

        private static bool CrossFloor(Map map, IntVec3 start, IntVec3 target) =>
            BandCompatibility.IsBanded(map) && !BandCompatibility.SameFloor(map, start, target);

        private static bool CheckCrossFloor(Pawn __0, IntVec3 __1, LocalTargetInfo __2, float __3, ref bool __result)
        {
            if (!CrossFloor(__0?.Map, __1, __2.Cell))
                return true;
            __result = (!__2.HasThing || __2.Thing.Map == __0.Map) &&
                shaft.TrySolve(__0.Map, __1, __2.Cell, __3, out _, out _);
            return false;
        }

        private static bool BeforeCast(Verb __instance, out Flight __state)
        {
            __state = casting;
            casting = null;
            var pawn = __instance.CasterPawn;
            var target = __instance.CurrentTarget;
            var map = pawn?.Map;
            if (!CrossFloor(map, pawn?.Position ?? IntVec3.Invalid, target.Cell))
                return true;
            if (!EnabledAtStartup ||
                !flyerGetters.TryGetValue(__instance.GetType(), out var getter) ||
                getter.Invoke(__instance, null) is ThingDef overrideDef && overrideDef != flyerDef ||
                target.HasThing && target.Thing.Map != map ||
                !validLanding(map, target.Cell) ||
                !shaft.TrySolve(map, pawn.Position, target.Cell, __instance.EffectiveRange, out var aperture, out var distance))
                return false;
            casting = new Flight { Opening = aperture, Distance = distance, Pawn = pawn, Destination = target.Cell };
            return true;
        }

        private static void AfterCast(Flight __state) => casting = __state;

        private static bool CheckNativeFlyer(Pawn __0, LocalTargetInfo __1, ThingDef __6) =>
            !CrossFloor(__0?.Map, __0?.Position ?? IntVec3.Invalid, __1.Cell) ||
            casting is Flight flight && flight.Pawn == __0 && flight.Destination == __1.Cell &&
                (__6 == null || __6 == flyerDef);

        private static void TrackFlight(ThingDef __0, Pawn __1, IntVec3 __2, Thing __result)
        {
            if (__0 != flyerDef || __result == null || casting is not Flight flight ||
                flight.Pawn != __1 || flight.Destination != __2)
                return;
            flight.Pawn = null;
            flightDistance.SetValue(__result, flight.Distance);
            flights.Add(__result, flight);
            hasTrackedFlights = true;
        }

        private static void SaveFlight(Thing __instance)
        {
            if (__instance.def != flyerDef)
                return;
            bool exists = flights.TryGetValue(__instance, out var flight);
            var aperture = exists ? flight.Opening : IntVec3.Invalid;
            Scribe_Values.Look(ref aperture, "aasb2ExtMiliraShaft", IntVec3.Invalid);
            if (!exists && Scribe.mode == LoadSaveMode.LoadingVars && aperture.IsValid)
            {
                flights.Add(__instance, new Flight { Opening = aperture });
                hasTrackedFlights = true;
            }
        }

        private static IEnumerable<CodeInstruction> PatchPosition(IEnumerable<CodeInstruction> instructions)
        {
            var code = new List<CodeInstruction>(instructions);
            var lerp = AccessTools.DeclaredMethod(typeof(Vector3), nameof(Vector3.LerpUnclamped),
                new[] { typeof(Vector3), typeof(Vector3), typeof(float) });
            if (code.FindAll(instruction => instruction.Calls(lerp)).Count != 1)
                throw new InvalidOperationException("Milira flyer interpolation changed.");
            int index = code.FindIndex(instruction => instruction.Calls(lerp));
            var former = code[index];
            var load = new CodeInstruction(OpCodes.Ldarg_0);
            load.labels.AddRange(former.labels);
            load.blocks.AddRange(former.blocks);
            code[index] = load;
            code.Insert(index + 1, new CodeInstruction(OpCodes.Call,
                AccessTools.DeclaredMethod(typeof(MiliraFlightCompatibility), nameof(Interpolate))));
            return code;
        }

        private static Vector3 Interpolate(Vector3 from, Vector3 to, float progress, Thing flyer)
        {
            if (!hasTrackedFlights || !flights.TryGetValue(flyer, out var flight))
                return Vector3.LerpUnclamped(from, to, progress);
            flight.Route ??= ShaftFlight.Route(flyer.Map, from, to, flight.Opening);
            // A missing band after loading must not place the flyer in the storage gap.
            return flight.Route == null ? from : ShaftFlight.Position(from, to, progress, flight.Route);
        }
    }
}
