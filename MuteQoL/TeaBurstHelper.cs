using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using LuminaAction = Lumina.Excel.Sheets.Action;
using LuminaStatus = Lumina.Excel.Sheets.Status;

namespace MuteQoL;

// Read-only TEA helper: shows phase, combat time and whether the /mburst state matches the fight.
// It never sends /wrath commands and never changes the burst state; it only looks.
public sealed unsafe partial class Plugin
{
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static ITargetManager TargetManager { get; private set; } = null!;

    private const string TeaCommand = "/mtea";
    private const uint TeaTerritory = 887;
    private const float P1GoAt = 28f;          // seconds after the pull when the P1 burst goes
    private const float P1HoldBelow = 0.15f;   // Living Liquid HP share at which the burst is held for the push
    private const float P2HoldBelow = 0.12f;   // Brute Justice and Cruise Chaser HP share, both
    // P3 runs on a fixed timeline (its enrage wipes). After Wormhole, Brute Justice, Cruise Chaser and Alexander stay for
    // the DPS check; in a top kill (FFLogs GJmdcR6PjCxtqTWr) it starts ~216 s after Temporal Stasis begins casting and
    // ~9 s after Summon Alexander begins. Barrel Stabilizer used less than ~105 s before it is not back for the check.
    private const float StasisToCheck = 216f;
    private const float SummonToCheck = 9f;
    private const float CheckReserve = 105f;
    private const float BuffCycle = 120f;
    private const float PotWindow = 15f;       // seconds after P4 starts in which the cue asks for the potion

    // An Automaton Queen needs ~13 s for her finisher. These are the seconds in which one summoned now would be cut off,
    // measured over eight kills (FFLogs Tz9dMjPhvpFWG8Lm among them): P3 counts from Temporal Stasis, P4 from The Final
    // Word. A window ends ~5 s before the boss is back, as her first hit comes ~6 s after the summon. The last P3 window
    // stays open into P4, where the saved battery goes out with the raid buffs.
    private static readonly (float From, float To)[] QueenP3Gaps = [(35, 105), (126, 180), (246, float.MaxValue)];
    private static readonly (float From, float To)[] QueenP4Gaps = [(66, 92), (154, 192)];
    private const float QueenP1Hp = 0.18f;     // Living Liquid dies within ~13 s from here
    private const float QueenP2Hp = 0.08f;     // Brute Justice and Cruise Chaser, both
    private const uint TheFinalWord = 18557;   // Perfect Alexander's first cast in P4
    private const float TargetableToFinalWord = 9f;

    // Two-minute party buffs, by name from the game data, plus the two the plan names by id.
    private static readonly string[] RaidBuffNames =
    [
        "Divination", "Brotherhood", "Battle Litany", "Technical Finish", "Searing Light",
        "Embolden", "Battle Voice", "Radiant Finale", "Arcane Circle", "Starry Muse",
    ];

    private enum TeaUnit : byte { None, LivingLiquid, BruteJustice, CruiseChaser, AlexanderPrime, PerfectAlexander }

    internal bool IsBurstHeld => isBurstHeld;

    private readonly HashSet<uint> raidBuffIds = [1878, 1185];
    private readonly HashSet<uint> p3DowntimeCasts = []; // Inception / Wormhole Formation, from the Action sheet
    private readonly HashSet<uint> stasisCasts = [];     // Temporal Stasis: P3 timeline anchor
    private readonly HashSet<uint> summonCasts = [];     // Summon Alexander: the DPS check is next
    private readonly Stopwatch phaseTimer = new();      // P4: runs from Perfect Alexander's first targetable moment
    private readonly Dictionary<ulong, TeaUnit> teaUnits = [];
    private readonly Stopwatch combatTimer = new();
    private bool teaTest;
    private bool teaPull;            // a pull is running; survives your own death and raise
    private DateTime teaOutSince;    // when you were last seen alive and out of combat during a pull
    // Phase changes and cutscenes drop the combat flag for several seconds (P3 starts after one); a pull only ends after a long
    // pause. A wipe and re-pull is caught separately: Living Liquid targetable again after P2 means a new pull.
    private static readonly TimeSpan PullEndGrace = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RepullAfter = TimeSpan.FromSeconds(10);
    private bool teaIdle;            // alive and out of combat for a while: the old pull is over or paused, no cue
    private uint teaLastTerritory;
    private int teaScanFrame;
    private bool teaMoved;
    private bool teaDragging; // left button went down on the window itself, not on the camera

    // Filled by the update tick, read by Draw.
    private int teaPhase;
    private int teaPhaseSeen; // highest phase this pull; survives untargetable downtimes
    private bool primeTargetable, primeDowntimeCast, perfectTargetable;
    // A formation cast ends a moment before Alexander leaves: the downtime counts from the cast until he is back.
    private bool p3Leaving, p3Left;
    private bool bossTargetable; // a phase boss can be attacked right now
    // The check starts at a fixed time; it ends when the party kills Brute Justice, Cruise Chaser and Alexander, so
    // its end and the P4 cinematic move with the kill speed. Over = none of them targetable any more.
    private bool p3CheckOn, p3CheckOver;
    private float p3CheckAt = -1f; // combat time of the P3 DPS check, -1 until Temporal Stasis is seen
    private float p4StartAt = -1f;
    private float p4FinalWordAt = -1f; // combat time The Final Word began, -1 until seen
    private float liquidHp = 1f, bruteHp = 1f, cruiseHp = 1f;
    private bool raidBuffUp, raidBuffWasUp;
    private float lastBuffAt = -1f;

    private void RegisterTea()
    {
        foreach (var row in DataManager.GetExcelSheet<LuminaStatus>())
            if (Array.IndexOf(RaidBuffNames, row.Name.ToString()) >= 0) raidBuffIds.Add(row.RowId);
        foreach (var row in DataManager.GetExcelSheet<LuminaAction>())
        {
            var name = row.Name.ToString();
            if (name.Contains("Inception", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Wormhole", StringComparison.OrdinalIgnoreCase))
                p3DowntimeCasts.Add(row.RowId);
            if (name.Equals("Temporal Stasis", StringComparison.OrdinalIgnoreCase)) stasisCasts.Add(row.RowId);
            if (name.Equals("Summon Alexander", StringComparison.OrdinalIgnoreCase)) summonCasts.Add(row.RowId);
        }

        CommandManager.AddHandler(TeaCommand, new CommandInfo(OnTeaCommand)
        {
            HelpMessage = "/mtea toggles the TEA burst helper, /mtea lock (position), /mtea test (show outside TEA, your target stands in for Living Liquid).",
        });
        PluginInterface.UiBuilder.Draw += DrawTeaHelper;
    }

    private void UnregisterTea()
    {
        PluginInterface.UiBuilder.Draw -= DrawTeaHelper;
        CommandManager.RemoveHandler(TeaCommand);
    }

    private void OnTeaCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "":
                config.TeaEnabled = !config.TeaEnabled;
                PluginInterface.SavePluginConfig(config);
                Chat.Print($"[MuteQoL] TEA helper {(config.TeaEnabled ? "on" : "off")}.");
                break;
            case "lock":
                config.TeaLocked = !config.TeaLocked;
                PluginInterface.SavePluginConfig(config);
                Chat.Print($"[MuteQoL] TEA helper {(config.TeaLocked ? "locked" : "unlocked: drag it into place")}.");
                break;
            case "test":
                teaTest = !teaTest;
                Chat.Print($"[MuteQoL] TEA test mode {(teaTest ? "on: your target stands in for Living Liquid" : "off")}.");
                break;
            case "units":
                DumpTeaUnits();
                break;
            default:
                Chat.Print("[MuteQoL] usage: /mtea [lock|test|units]");
                break;
        }
    }

    // /mtea units: what the helper sees right now. Run it when a cue is wrong and send the lines.
    private void DumpTeaUnits()
    {
        Chat.Print($"[MuteQoL] TEA: phase {teaPhase}, t {combatTimer.Elapsed.TotalSeconds:0}s, pull {teaPull}, check on {p3CheckOn} over {p3CheckOver} at {p3CheckAt:0}, prime targetable {primeTargetable}, brute/cruise targetable hp {bruteHp:0.00}/{cruiseHp:0.00}");
        for (var i = 0; i < ObjectTable.Length; i++)
        {
            if (ObjectTable[i] is not IBattleNpc npc || npc.MaxHp == 0) continue;
            var name = npc.Name.TextValue;
            if (name is not ("Living Liquid" or "Brute Justice" or "Cruise Chaser" or "Alexander Prime" or "Perfect Alexander") && !npc.IsTargetable) continue;
            Chat.Print($"[MuteQoL] {name} id {npc.GameObjectId:X} {(npc.IsTargetable ? "targetable" : "untargetable")} {(npc.IsDead ? "dead" : "alive")} hp {100f * npc.CurrentHp / npc.MaxHp:0.0}% cast {(npc.IsCasting ? npc.CastActionId : 0)}");
        }
    }

    // Called from OnUpdate: combat timer, phase and HP, raid buffs.
    private void TeaTick()
    {
        var territory = ClientState.TerritoryType;
        if (territory != teaLastTerritory)
        {
            teaUnits.Clear();
            teaLastTerritory = territory;
        }
        if (!config.TeaEnabled || (territory != TeaTerritory && !teaTest)) return;

        var inCombat = Condition[ConditionFlag.InCombat];
        // Dying can drop the combat flag, so a pull ends only once you are alive and out of combat for a moment
        // (wipe: everyone is back up at the start; kill: the fight is over). A raise mid-fight keeps the pull.
        var alive = ObjectTable.LocalPlayer is { CurrentHp: > 0 };
        teaIdle = false;
        if (inCombat)
        {
            var outFor = teaOutSince == DateTime.MaxValue ? TimeSpan.Zero : DateTime.UtcNow - teaOutSince;
            teaOutSince = DateTime.MaxValue;
            // P1 has no cutscenes, so being alive and out of combat there for a while and then fighting again is a new pull
            // (wipe and quick re-pull); dead time does not count, so a raise mid-fight keeps the pull.
            if (!teaPull || (teaPhaseSeen <= 1 && outFor >= RepullAfter))
            {
                teaPull = true;
                combatTimer.Restart();
                ResetTeaPull();
            }
        }
        else if (teaPull && alive)
        {
            if (teaOutSince == DateTime.MaxValue) teaOutSince = DateTime.UtcNow;
            else if (DateTime.UtcNow - teaOutSince >= PullEndGrace)
            {
                teaPull = false;
                combatTimer.Reset(); // next pull starts at 0:00
                ResetTeaPull();
            }
            else if (DateTime.UtcNow - teaOutSince >= RepullAfter) teaIdle = true;
        }

        if (++teaScanFrame % 5 == 0) ScanTeaUnits();

        raidBuffUp = false;
        if (ObjectTable.LocalPlayer is { } me)
        {
            var statuses = me.StatusList;
            for (var i = 0; i < statuses.Length; i++)
                if (statuses[i] is { } s && raidBuffIds.Contains(s.StatusId)) { raidBuffUp = true; break; }
        }
        if (raidBuffUp && !raidBuffWasUp && teaPull) lastBuffAt = (float)combatTimer.Elapsed.TotalSeconds;
        raidBuffWasUp = raidBuffUp;

        if (perfectTargetable && teaPull && !phaseTimer.IsRunning)
        {
            phaseTimer.Start();
            p4StartAt = (float)combatTimer.Elapsed.TotalSeconds;
        }
    }

    private void ResetTeaPull()
    {
        teaUnits.Clear();
        lastBuffAt = -1f;
        bruteHp = cruiseHp = 1f;
        raidBuffWasUp = false;
        teaPhaseSeen = teaPhase = 0;
        primeTargetable = primeDowntimeCast = perfectTargetable = p3CheckOn = p3CheckOver = false;
        p3Leaving = p3Left = false;
        p3CheckAt = -1f;
        phaseTimer.Reset();
        p4StartAt = p4FinalWordAt = -1f;
    }

    private void ScanTeaUnits()
    {
        var phase = 0;
        // Brute Justice and Cruise Chaser keep their last targetable HP for the pull: one leaving or dying first
        // must not read as full HP and turn the push hold into a GO.
        liquidHp = 1f;
        primeTargetable = primeDowntimeCast = perfectTargetable = false;
        var bruteOrCruiseTargetable = false;
        var liquidTargetable = false;
        var now = (float)combatTimer.Elapsed.TotalSeconds;

        if (teaTest && ClientState.TerritoryType != TeaTerritory)
        {
            teaPhase = 1;
            bossTargetable = true;
            if (TargetManager.Target is ICharacter target && target.MaxHp > 0) liquidHp = (float)target.CurrentHp / target.MaxHp;
            return;
        }

        for (var i = 0; i < ObjectTable.Length; i++)
        {
            if (ObjectTable[i] is not IBattleNpc npc || npc.IsDead || npc.MaxHp == 0) continue;
            if (!teaUnits.TryGetValue(npc.GameObjectId, out var unit))
            {
                unit = npc.Name.TextValue switch
                {
                    "Living Liquid" => TeaUnit.LivingLiquid,
                    "Brute Justice" => TeaUnit.BruteJustice,
                    "Cruise Chaser" => TeaUnit.CruiseChaser,
                    "Alexander Prime" => TeaUnit.AlexanderPrime,
                    "Perfect Alexander" => TeaUnit.PerfectAlexander,
                    _ => TeaUnit.None,
                };
                teaUnits[npc.GameObjectId] = unit;
            }
            var hp = (float)npc.CurrentHp / npc.MaxHp;
            switch (unit)
            {
                // HP only from targetable actors: untargetable helpers share the boss names and sit at full HP.
                case TeaUnit.LivingLiquid:
                    phase = Math.Max(phase, 1);
                    if (npc.IsTargetable) { liquidHp = Math.Min(liquidHp, hp); liquidTargetable = true; }
                    break;
                case TeaUnit.BruteJustice:
                    // They stand in the arena untargetable during P1 too: only a targetable one means P2.
                    if (npc.IsTargetable) phase = Math.Max(phase, 2);
                    if (npc.IsTargetable) bruteHp = Math.Min(bruteHp, hp);
                    bruteOrCruiseTargetable |= npc.IsTargetable;
                    break;
                case TeaUnit.CruiseChaser:
                    // They stand in the arena untargetable during P1 too: only a targetable one means P2.
                    if (npc.IsTargetable) phase = Math.Max(phase, 2);
                    if (npc.IsTargetable) cruiseHp = Math.Min(cruiseHp, hp);
                    bruteOrCruiseTargetable |= npc.IsTargetable;
                    break;
                case TeaUnit.AlexanderPrime:
                    // Untargetable "Alexander Prime" helpers cast in P1 too: only a targetable one or Temporal Stasis means P3.
                    if (npc.IsCasting && stasisCasts.Contains(npc.CastActionId) && p3CheckAt < 0 && teaPull)
                        p3CheckAt = now + StasisToCheck - npc.CurrentCastTime;
                    if (npc.IsCasting && summonCasts.Contains(npc.CastActionId))
                    {
                        var at = now + SummonToCheck - npc.CurrentCastTime;
                        if (p3CheckAt < 0 || at < p3CheckAt) p3CheckAt = at;
                    }
                    if (npc.IsTargetable || p3CheckAt >= 0) phase = Math.Max(phase, 3);
                    primeTargetable |= npc.IsTargetable;
                    primeDowntimeCast |= npc.IsCasting && p3DowntimeCasts.Contains(npc.CastActionId);
                    break;
                case TeaUnit.PerfectAlexander:
                    if (npc.IsTargetable) phase = 4; // sticky below; no untargetable actor may start P4 early
                    perfectTargetable |= npc.IsTargetable;
                    if (npc.IsCasting && npc.CastActionId == TheFinalWord && p4FinalWordAt < 0 && teaPull)
                        p4FinalWordAt = now - npc.CurrentCastTime;
                    break;
            }
        }

        bossTargetable = liquidTargetable || bruteOrCruiseTargetable || primeTargetable || perfectTargetable;

        if (primeDowntimeCast) (p3Leaving, p3Left) = (true, false);
        else if (p3Leaving && !primeTargetable) p3Left = true;
        else if (p3Left) p3Leaving = p3Left = false;

        // Living Liquid targetable again after P2 was seen: the party wiped and pulled again.
        if (teaPull && liquidTargetable && teaPhaseSeen >= 2)
        {
            combatTimer.Restart();
            ResetTeaPull();
            return;
        }
        // The phase only moves forward within a pull: Alexander Prime leaving or turning untargetable keeps P3.
        if (teaPull) teaPhaseSeen = Math.Max(teaPhaseSeen, phase);
        teaPhase = Math.Max(teaPhaseSeen, phase);
        // In P3, Brute Justice or Cruise Chaser targetable again near the expected time (or with no anchor), or the
        // time itself, starts the post-Wormhole DPS check. It runs until nothing of it is targetable (kill -> cinematic).
        if (teaPhase == 3 && !p3CheckOn)
        {
            var checkIn = p3CheckAt >= 0 ? p3CheckAt - now : float.MaxValue;
            if ((bruteOrCruiseTargetable && (p3CheckAt < 0 || checkIn <= 30)) || checkIn <= 0) p3CheckOn = true;
        }
        else if (p3CheckOn && !p3CheckOver && !bruteOrCruiseTargetable && !primeTargetable
                 && now - Math.Max(p3CheckAt, 0) > 10)
            p3CheckOver = true;
    }

    // True while the boss is about to leave or die, so a Queen summoned now would be cut off.
    private bool TeaBossLeavingSoon()
    {
        if (!teaPull || teaIdle) return false;
        var t = (float)combatTimer.Elapsed.TotalSeconds;
        switch (teaPhase)
        {
            case 1: return liquidHp <= QueenP1Hp;
            case 2: return bruteHp <= QueenP2Hp && cruiseHp <= QueenP2Hp;
            case 3: return p3CheckAt >= 0 && InWindow(QueenP3Gaps, t - (p3CheckAt - StasisToCheck));
            case 4:
                var from = p4FinalWordAt >= 0 ? p4FinalWordAt : p4StartAt >= 0 ? p4StartAt + TargetableToFinalWord : -1f;
                return from >= 0 && InWindow(QueenP4Gaps, t - from);
            default: return false;
        }
    }

    private static bool InWindow((float From, float To)[] windows, float at)
    {
        foreach (var (start, end) in windows)
            if (at >= start && at < end) return true;
        return false;
    }

    // Barrel Stabilizer ready now (MCH); for other jobs the two-minute window is treated as ready.
    private bool TwoMinuteReady()
    {
        if (ObjectTable.LocalPlayer is not { } me || me.ClassJob.RowId != MachinistJob) return true;
        var am = ActionManager.Instance();
        return am == null || am->IsActionOffCooldown(ActionType.Action, BarrelStabilizer);
    }

    private void DrawTeaHelper()
    {
        if (!config.TeaEnabled || !ClientState.IsLoggedIn || GameGui.GameUiHidden) return;
        if (ClientState.TerritoryType != TeaTerritory && !teaTest) return;

        var t = (float)combatTimer.Elapsed.TotalSeconds;

        TeaCue(t, isBurstHeld, out var cue, out var cueColor);

        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.AlwaysAutoResize
                    | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoSavedSettings
                    | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoCollapse;
        if (config.TeaLocked) flags |= ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoInputs;

        // TeaX is the window's horizontal centre, so changing cue lengths grow to both sides around one point.
        // While the mouse is held the window is left alone, so it can be dragged when unlocked.
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left) || config.TeaLocked) teaDragging = false;
        var dragging = teaDragging;
        if (!dragging)
            ImGui.SetNextWindowPos(new Vector2(config.TeaX, config.TeaY), ImGuiCond.Always, new Vector2(0.5f, 0f));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, new Vector4(0.05f, 0.05f, 0.08f, 0.85f));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 6));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 6f);

        if (ImGui.Begin("##MuteQoLTea", flags))
        {
            ImGui.SetWindowFontScale(1.2f);
            var minutes = (int)t / 60;
            var seconds = (int)t % 60;
            var queen = QueenWouldBeWasted() ? " | Queen waits" : "";
            ImGui.Text(teaPhase > 0 ? $"TEA P{teaPhase} | {minutes}:{seconds:00}{queen}" : $"TEA | {minutes}:{seconds:00}");
            ImGui.TextColored(cueColor, cue);
            if (!config.TeaLocked && ImGui.IsWindowHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left)) teaDragging = true;

            if (dragging)
            {
                var pos = ImGui.GetWindowPos();
                var center = pos.X + ImGui.GetWindowSize().X * 0.5f;
                if (center != config.TeaX || pos.Y != config.TeaY)
                {
                    config.TeaX = center;
                    config.TeaY = pos.Y;
                    teaMoved = true;
                }
            }
            else if (teaMoved)
            {
                teaMoved = false;
                PluginInterface.SavePluginConfig(config); // once, when the drag ends
            }
        }
        ImGui.End();

        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor();
    }

    // Picks line 2 for the current phase. GO beats HOLD, then phase-specific hints, then the quiet default.
    private void TeaCue(float t, bool held, out string cue, out Vector4 color)
    {
        var pulse = 0.55f + 0.45f * MathF.Sin((float)ImGui.GetTime() * 6f);
        var go = new Vector4(0.25f, 1f, 0.35f, pulse);
        var hold = new Vector4(1f, 0.55f, 0.1f, pulse);
        var quiet = new Vector4(0.75f, 0.75f, 0.75f, 1f);

        if (teaIdle)
        {
            cue = "waiting for the pull";
            color = quiet;
            return;
        }

        switch (teaPhase)
        {
            case 4: // no downtime in P4: never a HOLD cue
                // The party buffs land right at P4's start: the potion goes into that window.
                var pot = phaseTimer.IsRunning && phaseTimer.Elapsed.TotalSeconds < PotWindow ? "POT! " : "";
                if (held && perfectTargetable)
                {
                    cue = $">>> {pot}P4 GO! ALL IN! <<<";
                    color = go;
                    return;
                }
                if (!held)
                {
                    cue = $"{pot}P4 FULL SEND | Next ~{NextP4Buff(t):0}s";
                    color = new Vector4(0.45f, 0.9f, 0.5f, 1f);
                    return;
                }
                break;

            case 3:
            {
                var checkIn = p3CheckAt >= 0 ? p3CheckAt - t : float.MaxValue;
                if (p3CheckOver) break; // check killed: P4 cinematic, nothing to press
                if (p3CheckOn)
                {
                    cue = held ? ">>> P3 DPS CHECK: GO! <<<" : "P3 DPS CHECK | FULL SEND";
                    color = held ? go : new Vector4(0.45f, 0.9f, 0.5f, 1f);
                    return;
                }
                // Spending the two minutes now only pays if they are back for the check.
                var keepForCheck = checkIn < CheckReserve && TwoMinuteReady();
                if (held && primeTargetable && !p3Leaving && !keepForCheck)
                {
                    cue = ">>> PRESS GO! <<<";
                    color = go;
                    return;
                }
                if (keepForCheck)
                {
                    cue = held ? $"HOLD  (DPS check in {checkIn:0}s)" : $"!!! PRESS HOLD !!!  (DPS check in {checkIn:0}s)";
                    color = held ? new Vector4(1f, 0.4f, 0.4f, 1f) : hold;
                    return;
                }
                if (!held && p3Leaving && !p3Left)
                {
                    cue = "!!! PRESS HOLD !!!  (Downtime)";
                    color = hold;
                    return;
                }
                break;
            }

            default: // P1, P2 and the test mode
                var push = (teaPhase == 1 && liquidHp <= P1HoldBelow)
                           || (teaPhase == 2 && bruteHp <= P2HoldBelow && cruiseHp <= P2HoldBelow);
                // A held burst with something to hit and no reason to wait is lost damage: ask for GO, buffs or not.
                if (held && bossTargetable && !push && !(teaPhase == 1 && t < P1GoAt))
                {
                    cue = ">>> PRESS GO! <<<";
                    color = go;
                    return;
                }
                if (!held && push && bossTargetable)
                {
                    cue = "!!! PRESS HOLD !!!";
                    color = hold;
                    return;
                }
                if (held && teaPhase == 1 && t < P1GoAt)
                {
                    cue = $"HOLD  (GO in {MathF.Ceiling(P1GoAt - t):0}s)";
                    color = new Vector4(1f, 0.4f, 0.4f, 1f);
                    return;
                }
                break;
        }

        if (held) // never a quiet "OK" while the burst is still held
        {
            cue = "HOLD  (still held, GO when the boss is free)";
            color = new Vector4(1f, 0.4f, 0.4f, 1f);
            return;
        }

        if (lastBuffAt >= 0)
        {
            var next = lastBuffAt + BuffCycle - t;
            while (next < 0) next += BuffCycle;
            cue = $"OK - Next ~{next:0}s";
        }
        else cue = "OK";
        color = quiet;
    }

    // Seconds to the next two-minute window in P4: from the last raid buff seen in P4, else from P4's start.
    private float NextP4Buff(float t)
    {
        var from = lastBuffAt >= p4StartAt && p4StartAt >= 0 ? lastBuffAt : p4StartAt;
        if (from < 0) return BuffCycle;
        var next = from + BuffCycle - t;
        while (next < 0) next += BuffCycle;
        return next;
    }
}
