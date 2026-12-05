using System;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace MuteQoL;

// MCH only: after a long hold (TEA doll skip) heat sits above 50, and Wrath's Hypercharge comes before Barrel
// Stabilizer in its weave order. Overheat then blocks Barrel Stabilizer for ~10 s. Wildfire is paused with it:
// Wrath fires Wildfire right after a Hypercharge, and a Wildfire on cooldown (> 20 s) locks Barrel Stabilizer out.
// On GO both are unset explicitly until Barrel Stabilizer has gone out, then set again. Explicit set/unset never
// toggle blindly.
public sealed unsafe partial class Plugin
{
    private const uint MachinistJob = 31;
    private const uint BarrelStabilizer = 7414;
    private const uint FullMetalMachinist = 3866;        // granted by Barrel Stabilizer at level 100
    private const string WrathHypercharge = "8105";      // Preset MCH_ST_Adv_Hypercharge
    private const string WrathWildfire = "8108";         // Preset MCH_ST_Adv_WildFire
    private static readonly TimeSpan StabilizerWait = TimeSpan.FromSeconds(8);

    private DateTime? hyperchargeHeldUntil;

    // Called right after "/wrath burst custom resume".
    private void StabilizerFirstOnGo()
    {
        if (!config.BurstStabilizerFirst || ObjectTable.LocalPlayer is not { } me || me.ClassJob.RowId != MachinistJob) return;
        var am = ActionManager.Instance();
        if (am == null || !am->IsActionOffCooldown(ActionType.Action, BarrelStabilizer)) return;

        CommandManager.ProcessCommand($"/wrath unset {WrathHypercharge}");
        CommandManager.ProcessCommand($"/wrath unset {WrathWildfire}");
        hyperchargeHeldUntil = DateTime.UtcNow + StabilizerWait;
    }

    // Called right before "/wrath burst custom hold": give Hypercharge and Wildfire back first, so the hold decides about it.
    private void StabilizerFirstOnHold()
    {
        if (hyperchargeHeldUntil == null) return;
        hyperchargeHeldUntil = null;
        RestoreHyperchargeAndWildfire();
    }

    // Called every frame: Hypercharge and Wildfire come back once Barrel Stabilizer is out, or after the wait at the latest.
    private void StabilizerFirstTick()
    {
        if (hyperchargeHeldUntil is not { } until) return;
        var me = ObjectTable.LocalPlayer;
        var am = ActionManager.Instance();
        var stabilizerUsed = me != null && HasStatus(me, FullMetalMachinist)
                             || am != null && !am->IsActionOffCooldown(ActionType.Action, BarrelStabilizer);
        if (!stabilizerUsed && DateTime.UtcNow < until && me != null && me.ClassJob.RowId == MachinistJob) return;

        hyperchargeHeldUntil = null;
        RestoreHyperchargeAndWildfire();
    }

    // Unload or reload inside the wait: give both presets back, or Wrath keeps them off for good.
    private void StabilizerFirstOnUnload()
    {
        if (hyperchargeHeldUntil == null) return;
        hyperchargeHeldUntil = null;
        RestoreHyperchargeAndWildfire();
    }

    private void RestoreHyperchargeAndWildfire()
    {
        CommandManager.ProcessCommand($"/wrath set {WrathHypercharge}");
        CommandManager.ProcessCommand($"/wrath set {WrathWildfire}");
    }

    private static bool HasStatus(Dalamud.Game.ClientState.Objects.Types.IBattleChara who, uint statusId)
    {
        var statuses = who.StatusList;
        for (var i = 0; i < statuses.Length; i++)
            if (statuses[i] is { } s && s.StatusId == statusId) return true;
        return false;
    }
}
