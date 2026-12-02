using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Verse;
using Verse.AI;

namespace AASB2ExtendedCompatibility
{
    [StaticConstructorOnStartup]
    internal static class SkipdoorUnlimited
    {
        internal const string Package = "dcszar.skipdoorpathing";
        internal const string ForeignOwner = "DCSzar.SkipdoorPathing";
        private const string Owner = CompatibilityStatus.HarmonyId + ".skipdoor-unlimited";
        private static Func<Pawn, bool> hasPlan;
        private static AccessTools.FieldRef<Pawn_PathFollower, Pawn> pathPawn;

        static SkipdoorUnlimited()
        {
            if (!ModsConfig.IsActive(Package) || !SkiptechAutonomous.Ready)
                return;
            var harmony = new Harmony(Owner);
            try
            {
                var start = AccessTools.DeclaredMethod(typeof(Pawn_PathFollower), "StartPath",
                    new[] { typeof(LocalTargetInfo), typeof(PathEndMode) });
                var prefix = Harmony.GetPatchInfo(start)?.Prefixes.SingleOrDefault(p =>
                    p.owner == ForeignOwner && p.PatchMethod.Name == "Prefix" &&
                    p.PatchMethod.DeclaringType?.FullName == "SkipdoorPathing.HarmonyPatch_Pawn_PathFollower_StartPath")
                    ?.PatchMethod;
                if (prefix?.ReturnType != typeof(bool) || !prefix.IsStatic ||
                    !Matches(prefix, typeof(Pawn_PathFollower), typeof(LocalTargetInfo).MakeByRefType(), typeof(PathEndMode).MakeByRefType()))
                    throw new InvalidOperationException("The Unlimited StartPath prefix is missing or incompatible.");

                var assembly = prefix.DeclaringType.Assembly;
                var manager = assembly.GetType("SkipdoorPathing.SkipdoorTransitManager", true);
                var snapshot = AccessTools.DeclaredMethod(manager, "TryGetPlanDraftData", new[] {
                    typeof(Pawn), typeof(IntVec3).MakeByRefType(), typeof(int).MakeByRefType(),
                    typeof(LocalTargetInfo).MakeByRefType(), typeof(PathEndMode).MakeByRefType() });
                if (!typeof(MapComponent).IsAssignableFrom(manager) || snapshot?.ReturnType != typeof(bool) ||
                    snapshot.IsStatic || PatchProcessor.GetOriginalInstructions(prefix).Count(op => op.Calls(snapshot)) != 1)
                    throw new InvalidOperationException("The Unlimited transit component contract changed.");

                var bind = AccessTools.DeclaredMethod(typeof(SkipdoorUnlimited), nameof(BindPlan));
                var readPlan = (Func<Pawn, bool>)bind.MakeGenericMethod(manager).Invoke(null, new object[] { snapshot });
                pathPawn = AccessTools.FieldRefAccess<Pawn_PathFollower, Pawn>("pawn");
                harmony.Patch(prefix, prefix: new HarmonyMethod(typeof(SkipdoorUnlimited), nameof(PreserveMigCorpApproach)));
                if (!IntegrationStatus.Registered(prefix, Owner))
                    throw new InvalidOperationException("The Unlimited pathing guard did not register.");
                hasPlan = readPlan;
            }
            catch (Exception error)
            {
                try { harmony.UnpatchAll(Owner); }
                catch (Exception rollback) { IntegrationStatus.NoteFailure("Skipdoor Unlimited", "rollback", rollback); }
                IntegrationStatus.NoteFailure("Skipdoor Unlimited", "portal ownership", error);
                Log.WarningOnce("[AASB2 Extended] Skipdoor Pathing (Unlimited) separation unavailable: " +
                    error.GetBaseException().Message, 547350216);
            }
        }

        private delegate bool ReadPlan<THost>(THost host, Pawn pawn, out IntVec3 entry, out int draftedLock,
            out LocalTargetInfo finalDestination, out PathEndMode finalMode);

        private static Func<Pawn, bool> BindPlan<THost>(MethodInfo snapshot) where THost : MapComponent
        {
            var read = (ReadPlan<THost>)Delegate.CreateDelegate(typeof(ReadPlan<THost>), snapshot);
            return pawn => pawn.Map?.GetComponent(typeof(THost)) is THost host && read(host, pawn, out _, out _, out _, out _);
        }

        private static bool Matches(MethodInfo method, params Type[] parameters) =>
            method.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(parameters);

        internal static bool HasPlan(Pawn pawn) => hasPlan?.Invoke(pawn) == true;

        private static bool PreserveMigCorpApproach(Pawn_PathFollower __0, ref bool __result)
        {
            if (!SkiptechAutonomous.OwnsPortalApproach(pathPawn(__0)))
                return true;
            // Keep the already-selected waypoint and let StartPath execute.
            __result = true;
            return false;
        }
    }
}
