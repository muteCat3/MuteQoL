using System;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.JobGauge.Types;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.IoC;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace MuteQoL;

// MCH only. Two things Wrath does not do with the Automaton Queen:
// 1. Against bosses Wrath summons her only to avoid overcapping (battery 100, > 80 before Air Anchor, > 90 after Slug
//    Shot), never for the buffs. A top TEA kill summons her in every two-minute window at 60-90 battery. After GO this
//    summons her once, as soon as battery is 50+, in a weave slot, within the window.
// 2. In TEA, Wrath also summons her seconds before the boss leaves, and she does little or nothing. While that would
//    happen, Wrath's Queen is switched off (WrathLease.cs); the battery is kept and goes out once the boss is back.
public sealed unsafe partial class Plugin
{
    [PluginService] internal static IJobGauges JobGauges { get; private set; } = null!;

    private const uint AutomatonQueen = 16501;
    private const int GcdRecastGroup = 57;
    private const float WeaveRoom = 0.7f; // seconds left on the GCD needed to weave without clipping
    private static readonly TimeSpan QueenWindow = TimeSpan.FromSeconds(20);

    private DateTime? queenWantedUntil;

    // Called after "/wrath burst custom resume".
    private void QueenOnGo()
    {
        if (!config.BurstQueen || ObjectTable.LocalPlayer is not { } me || me.ClassJob.RowId != MachinistJob) return;
        queenWantedUntil = DateTime.UtcNow + QueenWindow;
    }

    private void QueenOnHold() => queenWantedUntil = null;

    private bool QueenWouldBeWasted() =>
        config.BurstQueen && config.TeaEnabled && ClientState.TerritoryType == TeaTerritory
        && ObjectTable.LocalPlayer is { } me && me.ClassJob.RowId == MachinistJob && TeaBossLeavingSoon();

    // Called every frame.
    private void QueenTick()
    {
        if (queenWantedUntil is not { } until) return;
        if (!config.BurstQueen || DateTime.UtcNow >= until || ObjectTable.LocalPlayer is not { } me || me.ClassJob.RowId != MachinistJob)
        {
            queenWantedUntil = null;
            return;
        }
        if (isBurstHeld)
        {
            queenWantedUntil = null;
            return;
        }
        if (QueenWouldBeWasted()) return;
        // A living, targetable enemy only: not into a phase jump, a dead boss or a friendly NPC.
        if (!Condition[ConditionFlag.InCombat] || TargetManager.Target is not IBattleNpc npc || npc.IsDead || !npc.IsTargetable
            || npc.BattleNpcKind != Dalamud.Game.ClientState.Objects.Enums.BattleNpcSubKind.Combatant) return;

        var gauge = JobGauges.Get<MCHGauge>();
        if (gauge.IsRobotActive)
        {
            queenWantedUntil = null; // she is out already (Wrath or by hand)
            return;
        }
        if (gauge.Battery < 50) return;

        var am = ActionManager.Instance();
        if (am == null || am->AnimationLock > 0 || am->ActionQueued) return;
        if (am->GetActionStatus(ActionType.Action, AutomatonQueen) != 0) return;
        var gcd = am->GetRecastGroupDetail(GcdRecastGroup);
        // Only between GCDs: with the GCD idle (phase start, after downtime) she would delay the first GCD.
        if (gcd == null || !gcd->IsActive || gcd->Total - gcd->Elapsed < WeaveRoom) return;

        if (am->UseAction(ActionType.Action, AutomatonQueen)) queenWantedUntil = null;
    }
}
