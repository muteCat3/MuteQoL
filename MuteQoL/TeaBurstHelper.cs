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
    private const float BuffCycle = 120f;

    // Two-minute party buffs, by name from the game data, plus the two the plan names by id.
    private static readonly string[] RaidBuffNames =
    [
        "Divination", "Brotherhood", "Battle Litany", "Technical Finish", "Searing Light",
        "Embolden", "Battle Voice", "Radiant Finale", "Arcane Circle", "Starry Muse",
    ];

    private enum TeaUnit : byte { None, LivingLiquid, BruteJustice, CruiseChaser, AlexanderPrime, PerfectAlexander }

    internal bool IsBurstHeld => isBurstHeld;

    private readonly HashSet<uint> raidBuffIds = [1878, 1185];
    private readonly Dictionary<ulong, TeaUnit> teaUnits = [];
    private readonly Stopwatch combatTimer = new();
    private bool teaTest;
    private bool wasInCombat;
    private uint teaLastTerritory;
    private int teaScanFrame;
    private bool teaMoved;

    // Filled by the update tick, read by Draw.
    private int teaPhase;
    private float liquidHp = 1f, bruteHp = 1f, cruiseHp = 1f;
    private bool raidBuffUp, raidBuffWasUp;
    private float lastBuffAt = -1f;

    private void RegisterTea()
    {
        foreach (var row in DataManager.GetExcelSheet<LuminaStatus>())
            if (Array.IndexOf(RaidBuffNames, row.Name.ToString()) >= 0) raidBuffIds.Add(row.RowId);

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
            default:
                Chat.Print("[MuteQoL] usage: /mtea [lock|test]");
                break;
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
        if (inCombat && !wasInCombat)
        {
            combatTimer.Restart();
            teaUnits.Clear();
            lastBuffAt = -1f;
            raidBuffWasUp = false;
        }
        else if (!inCombat && wasInCombat)
        {
            combatTimer.Reset(); // wipe or kill: next pull starts at 0:00
        }
        wasInCombat = inCombat;

        if (++teaScanFrame % 5 == 0) ScanTeaUnits();

        raidBuffUp = false;
        if (ObjectTable.LocalPlayer is { } me)
        {
            var statuses = me.StatusList;
            for (var i = 0; i < statuses.Length; i++)
                if (statuses[i] is { } s && raidBuffIds.Contains(s.StatusId)) { raidBuffUp = true; break; }
        }
        if (raidBuffUp && !raidBuffWasUp && inCombat) lastBuffAt = (float)combatTimer.Elapsed.TotalSeconds;
        raidBuffWasUp = raidBuffUp;
    }

    private void ScanTeaUnits()
    {
        teaPhase = 0;
        liquidHp = bruteHp = cruiseHp = 1f;

        if (teaTest && ClientState.TerritoryType != TeaTerritory)
        {
            teaPhase = 1;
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
                case TeaUnit.LivingLiquid: teaPhase = Math.Max(teaPhase, 1); liquidHp = hp; break;
                case TeaUnit.BruteJustice: teaPhase = Math.Max(teaPhase, 2); bruteHp = hp; break;
                case TeaUnit.CruiseChaser: teaPhase = Math.Max(teaPhase, 2); cruiseHp = hp; break;
                case TeaUnit.AlexanderPrime: teaPhase = Math.Max(teaPhase, 3); break;
                case TeaUnit.PerfectAlexander: teaPhase = 4; break;
            }
        }
    }

    private void DrawTeaHelper()
    {
        if (!config.TeaEnabled || !ClientState.IsLoggedIn || GameGui.GameUiHidden) return;
        if (ClientState.TerritoryType != TeaTerritory && !teaTest) return;

        var t = (float)combatTimer.Elapsed.TotalSeconds;
        var held = isBurstHeld;
        var pulse = 0.55f + 0.45f * MathF.Sin((float)ImGui.GetTime() * 6f);

        // Cue order: GO beats HOLD, then the opener countdown, then the quiet default.
        string cue;
        Vector4 cueColor;
        if (held && (raidBuffUp || (teaPhase == 1 && t >= P1GoAt && liquidHp > P1HoldBelow)))
        {
            cue = ">>> PRESS GO! <<<";
            cueColor = new Vector4(0.25f, 1f, 0.35f, pulse);
        }
        else if (!held && ((teaPhase == 1 && liquidHp <= P1HoldBelow)
                           || (teaPhase == 2 && bruteHp <= P2HoldBelow && cruiseHp <= P2HoldBelow)))
        {
            cue = "!!! PRESS HOLD !!!";
            cueColor = new Vector4(1f, 0.55f, 0.1f, pulse);
        }
        else if (held && teaPhase == 1 && t < P1GoAt)
        {
            cue = $"HOLD  (GO in {MathF.Ceiling(P1GoAt - t):0}s)";
            cueColor = new Vector4(1f, 0.4f, 0.4f, 1f);
        }
        else if (lastBuffAt >= 0)
        {
            var next = lastBuffAt + BuffCycle - t;
            while (next < 0) next += BuffCycle;
            cue = $"OK - Next ~{next:0}s";
            cueColor = new Vector4(0.75f, 0.75f, 0.75f, 1f);
        }
        else
        {
            cue = "OK";
            cueColor = new Vector4(0.75f, 0.75f, 0.75f, 1f);
        }

        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.AlwaysAutoResize
                    | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoSavedSettings
                    | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoCollapse;
        if (config.TeaLocked) flags |= ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoInputs;

        // TeaX is the window's horizontal centre, so changing cue lengths grow to both sides around one point.
        // While the mouse is held the window is left alone, so it can be dragged when unlocked.
        var dragging = !config.TeaLocked && ImGui.IsMouseDown(ImGuiMouseButton.Left);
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
            ImGui.Text(teaPhase > 0 ? $"TEA P{teaPhase} | {minutes}:{seconds:00}" : $"TEA | {minutes}:{seconds:00}");
            ImGui.TextColored(cueColor, cue);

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
}
