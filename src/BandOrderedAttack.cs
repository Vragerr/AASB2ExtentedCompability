using System;
using System.Collections.Generic;
using AsAboveSoBelow;
using HarmonyLib;
using Verse;
using VEF.Weapons;

namespace AASB2ExtendedCompatibility;

internal static class BandOrderedAttack
{
    internal static void Install()
    {
        if (AccessTools.TypeByName("VEF.Weapons.CompMultiVerbWeapon") == null)
            return;
        var harmony = new Harmony(CompatibilityStatus.HarmonyId + ".ordered-weapon-mode");
        try
        {
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.TryStartAttack)),
                transpiler: new HarmonyMethod(typeof(BandOrderedAttack), nameof(KeepOrderedVerb)));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            IntegrationStatus.NoteFailure("Projectile flight", "ordered weapon mode", error);
        }
    }

    private static IEnumerable<CodeInstruction> KeepOrderedVerb(IEnumerable<CodeInstruction> code) =>
        NativePatchContract.ReplaceCall(code, typeof(BandOrderedAttack),
            AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.TryGetAttackVerb)), nameof(ResolveVerb),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarg_1));

    private static Verb ResolveVerb(Pawn pawn, Thing target, bool manual, bool turrets, LocalTargetInfo aim)
    {
        var native = pawn.TryGetAttackVerb(target, manual, turrets);
        if (!aim.IsValid || pawn.CurJob is not { targetA: var jobTarget, verbToUse: Verb_LaunchProjectile ordered } job ||
            native == ordered || job.def != RimWorld.JobDefOf.AttackStatic || jobTarget != aim ||
            ABBands.CompOf(pawn.Map) is not { Banded: true } bands || bands.BandOf(aim.Cell) == bands.BandOf(pawn.Position) ||
            pawn.equipment?.Primary is not { } equipment || ordered.EquipmentSource != equipment || ordered.Caster != pawn ||
            equipment.TryGetComp<CompMultiVerbWeapon>()?.ActiveVerb != ordered || !ordered.Available())
            return native;
        return ordered;
    }
}
