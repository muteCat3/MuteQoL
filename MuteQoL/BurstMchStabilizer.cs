using System;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.JobGauge.Types;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace MuteQoL;

// MCH only: Wrath weaves Hypercharge before Barrel Stabilizer, fires Wildfire right after it, and then keeps Barrel
// Stabilizer back until Wildfire is within 20 s again: that Stabilizer comes ~100 s late or not at all. It happens when
// heat is up as Stabilizer comes in: after a long hold, or at a phase start where Gauss Round and Ricochet take the
// first weave slots. So while Stabilizer is due, Hypercharge and Wildfire wait until it has gone out.
public sealed unsafe partial class Plugin
{
    private const uint MachinistJob = 31;
    private const uint BarrelStabilizer = 7414;
    private const uint Wildfire = 2878;
    private const uint FullMetalMachinist = 3866; // granted by Barrel Stabilizer at level 100
    private const int StabilizerLevel = 66;
    private const int OpenerLevel = 90;           // below it Wrath has no MCH opener (TEA is level 80)
    private const float WildfireSoon = 20f;       // Wrath's own condition for pressing Barrel Stabilizer
    private const float StabilizerWait = 15f;     // seconds of rolling GCDs on a target without Wrath pressing it
    private const string StabilizerPreset = "MCH_ST_Adv_Stabilizer";
    private static readonly TimeSpan CombatGrace = TimeSpan.FromSeconds(30); // shorter gaps are downtimes of one fight
    private static readonly TimeSpan OpenerTime = TimeSpan.FromSeconds(10);

    private float stabilizerWaited;
    private DateTime lastCombat;
    private DateTime fightStart;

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

    // Stays true during a hold, so it is already in place on GO. Where Wrath has an opener it stays out of the pull: the
    // opener orders these itself, and starts over when Wildfire reads as not ready at its first step.
    private bool StabilizerFirstWanted()
    {
        var now = DateTime.UtcNow;
        var inCombat = Condition[ConditionFlag.InCombat];
        if (Condition[ConditionFlag.Unconscious]) lastCombat = default; // after a wipe the next pull is a new fight
        else if (inCombat)
        {
            if (now - lastCombat > CombatGrace) fightStart = now;
            lastCombat = now;
        }
        var openerMayRun = ObjectTable.LocalPlayer?.Level >= OpenerLevel && now - fightStart < OpenerTime;
        if (!config.BurstStabilizerFirst || !inCombat || openerMayRun || !StabilizerDue())
        {
            stabilizerWaited = 0;
            return false;
        }
        if (isBurstHeld)
        {
            stabilizerWaited = 0;
            return true;
        }
        if (!WrathPresetOn(StabilizerPreset)) return false; // switched off in Wrath: nothing to wait for

        // Only time in which Wrath could weave it counts; a downtime or a lost target starts over.
        var am = ActionManager.Instance();
        var gcd = am == null ? null : am->GetRecastGroupDetail(GcdRecastGroup);
        if (TargetManager.Target is not IBattleNpc { IsTargetable: true, IsDead: false }) stabilizerWaited = 0;
        else if (gcd != null && gcd->IsActive && !JobGauges.Get<MCHGauge>().IsOverheated)
            stabilizerWaited += (float)Framework.UpdateDelta.TotalSeconds;
        return stabilizerWaited < StabilizerWait;
    }

    // The preset as Wrath would use it now; off while Wrath is not loaded.
    private bool WrathPresetOn(string preset)
    {
        try
        {
            return PluginInterface.GetIpcSubscriber<string, bool>("WrathCombo.GetComboOptionState").InvokeFunc(preset);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool HasStatus(IBattleChara who, uint statusId)
    {
        var statuses = who.StatusList;
        for (var i = 0; i < statuses.Length; i++)
            if (statuses[i] is { } s && s.StatusId == statusId) return true;
        return false;
    }
}
