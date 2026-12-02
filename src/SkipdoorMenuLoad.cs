using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AASB2ExtendedCompatibility
{
    [StaticConstructorOnStartup]
    internal static class SkipdoorMenuLoad
    {
        internal const string Package = "gabrieel1482.skipdoormenu";
        private const string Title = "Skipdoor Menu older-save transporter";
        private const string Owner = CompatibilityStatus.HarmonyId + ".skipdoor-menu-load";
        private static HashSet<ThingDef> portals;

        static SkipdoorMenuLoad()
        {
            if (!ModsConfig.IsActive(Package))
                return;
            var harmony = new Harmony(Owner);
            try
            {
                var launcher = AccessTools.TypeByName("SkipdoorMenu.CompProperties_SkipdoorLauncher");
                if (!typeof(CompProperties).IsAssignableFrom(launcher))
                    throw new InvalidOperationException("The Skipdoor Menu launcher properties are missing.");

                portals = new HashSet<ThingDef>();
                foreach (string name in new[] { "MigcorpSkipdoor", "ArchotechSkipdoor", "VPE_Skipdoor" })
                {
                    var def = DefDatabase<ThingDef>.GetNamedSilentFail(name);
                    if (def?.comps == null || !def.comps.Any(comp => comp?.GetType() == launcher) ||
                        def.comps.Count(comp => comp?.compClass == typeof(CompTransporter)) != 1)
                        continue;
                    portals.Add(def);
                }
                if (portals.Count == 0)
                    throw new InvalidOperationException("No portal has the expected launcher and transporter.");

                var type = typeof(CompTransporter);
                var expose = AccessTools.DeclaredMethod(type, nameof(CompTransporter.PostExposeData), Type.EmptyTypes);
                var owner = AccessTools.DeclaredField(type, "innerContainer");
                var group = AccessTools.DeclaredField(type, "groupID");
                if (expose?.ReturnType != typeof(void) || owner?.FieldType != typeof(ThingOwner) ||
                    group?.FieldType != typeof(int))
                    throw new InvalidOperationException("The native transporter save contract changed.");
                var body = PatchProcessor.GetOriginalInstructions(expose);
                if (!body.Any(op => op.opcode == OpCodes.Ldflda && Equals(op.operand, owner)) ||
                    !body.Any(op => op.opcode == OpCodes.Ldflda && Equals(op.operand, group)) ||
                    !body.Any(op => op.opcode == OpCodes.Ldstr && Equals(op.operand, "innerContainer")) ||
                    !body.Any(op => op.opcode == OpCodes.Ldstr && Equals(op.operand, "groupID")))
                    throw new InvalidOperationException("The native transporter save fields changed.");
                harmony.Patch(expose, postfix: new HarmonyMethod(typeof(SkipdoorMenuLoad), nameof(RestoreMissingContainer)));
                if (!IntegrationStatus.Registered(expose, Owner))
                    throw new InvalidOperationException("The portal load patch did not register.");
            }
            catch (Exception error)
            {
                try { harmony.UnpatchAll(Owner); }
                catch (Exception rollback) { IntegrationStatus.NoteFailure(Title, "rollback", rollback); }
                IntegrationStatus.NoteFailure(Title, "transporter load", error);
                Log.WarningOnce("[AASB2 Extended] " + Title + ": " + error.GetBaseException().Message, 356849117);
            }
        }

        private static void RestoreMissingContainer(CompTransporter __instance, ref ThingOwner ___innerContainer, ref int ___groupID)
        {
            if (Scribe.mode != LoadSaveMode.LoadingVars || ___innerContainer != null ||
                __instance.parent?.def is not ThingDef def || !portals.Contains(def) ||
                Scribe.loader.curXmlParent is not System.Xml.XmlNode node || node["innerContainer"] != null)
                return;

            // Scribe read no transporter object from the old save. Restore the
            // constructor's empty owner before reference resolution and spawning.
            ___innerContainer = new ThingOwner<Thing>(__instance);
            if (node["groupID"] == null)
                ___groupID = -1;
        }
    }
}
