using System;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.JobGauge.Types;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace MuteQoL;

// MCH only: Wrath weaves Hypercharge before Barrel Stabilizer, fires Wildfire right after it, and then keeps Barrel
// Stabilizer back until Wildfire is within 20 s again: that Stabilizer comes ~100 s late or not at all. It happens when
// heat is up as Stabilizer comes in: after a long hold, or at a phase start where Gauss Round and Ricochet take the
// first weave slots. So whenever Stabilizer is due and the burst is not held, Hypercharge and Wildfire are unset until
// it has gone out, then set again. Explicit set/unset never toggle blindly.
public sealed unsafe partial class Plugin
{
    private const uint MachinistJob = 31;
    private const uint BarrelStabilizer = 7414;
    private const uint Wildfire = 2878;
    private const uint FullMetalMachinist = 3866;        // granted by Barrel Stabilizer at level 100
    private const int StabilizerLevel = 66;
    private const float WildfireSoon = 20f;              // Wrath's own condition for pressing Barrel Stabilizer
    private const float StabilizerWait = 8f;             // seconds with a target in which Wrath has not pressed it
    private const string WrathHypercharge = "8105";      // Preset MCH_ST_Adv_Hypercharge
    private const string WrathWildfire = "8108";         // Preset MCH_ST_Adv_WildFire
    private static readonly TimeSpan CombatGrace = TimeSpan.FromSeconds(30);

    private float stabilizerWaited;
    private bool stabilizerGivenUp;   // Wrath did not press it (preset off, playing by hand): leave Wrath alone this time
    private bool stabilizerResumed;   // a burst resume switched Hypercharge and Wildfire on again
    private DateTime lastCombat;

    // Ready, and Wildfire close enough that Wrath would press it.
    private bool StabilizerDue()
    {
        var me = ObjectTable.LocalPlayer;
        var am = ActionManager.Instance();
        if (me == null || am == null || me.ClassJob.RowId != MachinistJob || me.Level < StabilizerLevel) return false;
        if (!am->IsActionOffCooldown(ActionType.Action, BarrelStabilizer) || HasStatus(me, FullMetalMachinist)) return false;
        return am->IsActionOffCooldown(ActionType.Action, Wildfire)
               || am->GetRecastTime(ActionType.Action, Wildfire) - am->GetRecastTimeElapsed(ActionType.Action, Wildfire) <= WildfireSoon;
    }

    // Called right after "/wrath burst custom resume": before Wrath gets to weave Hypercharge.
    private void StabilizerFirstOnGo()
    {
        stabilizerGivenUp = false;
        stabilizerWaited = 0;
        if (config.BurstStabilizerFirst && StabilizerDue()) HoldHyperchargeAndWildfire();
    }

    // Called right before "/wrath burst custom hold": give Hypercharge and Wildfire back first, so the hold decides about it.
    private void StabilizerFirstOnHold()
    {
        stabilizerWaited = 0;
        RestoreHyperchargeAndWildfire();
    }

    // Called every frame. Stays armed through downtimes, so it is in place when the boss comes back.
    private void StabilizerFirstTick()
    {
        if (!ClientState.IsLoggedIn) return;
        var resumed = stabilizerResumed;
        stabilizerResumed = false;
        var inCombat = Condition[ConditionFlag.InCombat];
        if (inCombat) lastCombat = DateTime.UtcNow;

        var due = StabilizerDue();
        if (!due)
        {
            stabilizerGivenUp = false;
            stabilizerWaited = 0;
        }

        if (!due || stabilizerGivenUp || !config.BurstStabilizerFirst || isBurstHeld || DateTime.UtcNow - lastCombat > CombatGrace)
        {
            // During a hold Wrath keeps both off anyway: GO comes first, then they are set again.
            if (!config.BurstHeldJobs.Contains(MachinistJob)) RestoreHyperchargeAndWildfire();
            return;
        }

        if (!config.BurstHyperchargeOff || resumed) HoldHyperchargeAndWildfire();
        // The wait only counts while Wrath could press it.
        if (inCombat && TargetManager.Target is IBattleNpc { IsTargetable: true, IsDead: false } && !JobGauges.Get<MCHGauge>().IsOverheated)
        {
            stabilizerWaited += (float)Framework.UpdateDelta.TotalSeconds;
            stabilizerGivenUp = stabilizerWaited >= StabilizerWait;
        }
    }

    // Unload or reload while unset: give both presets back, or Wrath keeps them off for good.
    private void StabilizerFirstOnUnload() => RestoreHyperchargeAndWildfire();

    private void HoldHyperchargeAndWildfire()
    {
        stabilizerResumed = false;
        var hypercharge = CommandManager.ProcessCommand($"/wrath unset {WrathHypercharge}");
        var wildfire = CommandManager.ProcessCommand($"/wrath unset {WrathWildfire}");
        if (hypercharge && wildfire) NoteHyperchargeOff(true);
    }

    private void RestoreHyperchargeAndWildfire()
    {
        if (!config.BurstHyperchargeOff) return;
        var hypercharge = CommandManager.ProcessCommand($"/wrath set {WrathHypercharge}");
        var wildfire = CommandManager.ProcessCommand($"/wrath set {WrathWildfire}");
        if (hypercharge && wildfire) NoteHyperchargeOff(false);
    }

    // Saved, so a crash or game exit cannot leave both off for good.
    private void NoteHyperchargeOff(bool off)
    {
        if (config.BurstHyperchargeOff == off) return;
        config.BurstHyperchargeOff = off;
        PluginInterface.SavePluginConfig(config);
    }

    private static bool HasStatus(IBattleChara who, uint statusId)
    {
        var statuses = who.StatusList;
        for (var i = 0; i < statuses.Length; i++)
            if (statuses[i] is { } s && s.StatusId == statusId) return true;
        return false;
    }
}
