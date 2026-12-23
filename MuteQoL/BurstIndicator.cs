using System.Numerics;
using System;
using System.Collections.Generic;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Chat;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin.Services;

namespace MuteQoL;

// Holds WrathCombo's custom burst with explicit enable/disable commands (never a blind toggle) and shows
// the state as a small badge. The state starts as "go" on every load, matching Wrath's own default.
public sealed unsafe partial class Plugin
{
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;

    private const string BurstCommand = "/mburst";
    private static readonly Vector4 HoldColor = new(0.80f, 0.10f, 0.10f, 0.92f);
    private static readonly Vector4 GoColor = new(0.10f, 0.55f, 0.15f, 0.92f);

    // Held in this session, per job; the badge, Queen and the TEA cues follow the job being played.
    private readonly HashSet<uint> heldJobs = [];
    private bool isBurstHeld => CurrentJob() is var job && job != 0 && heldJobs.Contains(job);
    private static uint CurrentJob() => ObjectTable.LocalPlayer?.ClassJob.RowId ?? 0;
    private bool burstMoved;
    private bool burstDragging; // left button went down on the badge itself, not on the camera

    private void RegisterBurst()
    {
        CommandManager.AddHandler(BurstCommand, new CommandInfo(OnBurstCommand)
        {
            HelpMessage = "/mburst toggles burst hold, /mburst hold|off, /mburst go|on, /mburst lock (overlay), /mburst mode (always / hold only), /mburst bsfirst (MCH: Barrel Stabilizer before Hypercharge on GO), /mburst queen (MCH: Automaton Queen at 50+ battery on GO).",
        });
        PluginInterface.UiBuilder.Draw += DrawBurstIndicator;
        Chat.ChatMessageUnhandled += OnWrathBurstMessage;
        // The badge starts as GO. A hold MuteQoL left behind (unload, crash, game exit) is resumed by BurstResumeTick
        // once that job is played and Wrath takes the command.
        if (config.BurstHeldJob != 0)
        {
            if (!config.BurstHeldJobs.Contains(config.BurstHeldJob)) config.BurstHeldJobs.Add(config.BurstHeldJob);
            config.BurstHeldJob = 0;
            PluginInterface.SavePluginConfig(config);
        }
    }

    private void UnregisterBurst()
    {
        // Give Wrath the current job's burst back while we can; other held jobs stay saved and resume on the next load.
        if (isBurstHeld && CommandManager.ProcessCommand("/wrath burst custom resume"))
            NoteBurstHeld(false);
        Chat.ChatMessageUnhandled -= OnWrathBurstMessage;
        PluginInterface.UiBuilder.Draw -= DrawBurstIndicator;
        CommandManager.RemoveHandler(BurstCommand);
    }

    // Wrath confirms every custom-burst command in chat ("MCH Burst Custom HELD|RESUMED|TOGGLED"). Following it keeps
    // the badge right when Wrath is driven directly, by another macro or by its own UI command.
    private void OnWrathBurstMessage(IChatMessage message)
    {
        var text = message.Message.TextValue;
        var at = text.IndexOf("Burst Custom ", StringComparison.Ordinal);
        if (at < 0) return;
        var word = text.AsSpan(at + "Burst Custom ".Length).Trim();
        bool held;
        if (word.StartsWith("HELD", StringComparison.Ordinal)) held = true;
        else if (word.StartsWith("RESUMED", StringComparison.Ordinal)) held = false;
        else if (word.StartsWith("TOGGLED", StringComparison.Ordinal)) held = !isBurstHeld;
        else return;
        NoteBurstHeld(held);
        if (held) HeldFromWrath();
        else NoteBurstResumed();
    }

    // A resume switches every preset in Wrath's burst list on again, the ones switched off here too.
    private void NoteBurstResumed() => queenResumed = stabilizerResumed = true;

    // A hold from another macro or Wrath's UI: stop a pending Queen, and end a running Barrel Stabilizer wait, which
    // would otherwise set Hypercharge and Wildfire again in the middle of the hold. They are set back first and the
    // hold is sent again, so Wrath's own burst list decides whether they stay off.
    private void HeldFromWrath()
    {
        QueenOnHold();
        if (!config.BurstHyperchargeOff) return;
        RestoreHyperchargeAndWildfire();
        CommandManager.ProcessCommand("/wrath burst custom hold");
    }

    // Tracks the hold for the job being played (Wrath's hold is per job) and saves it, so it survives an unload or game exit.
    private void NoteBurstHeld(bool held)
    {
        var job = CurrentJob();
        if (job == 0) return;
        if (held) heldJobs.Add(job);
        else heldJobs.Remove(job);
        var changed = held ? !config.BurstHeldJobs.Contains(job) : config.BurstHeldJobs.Contains(job);
        if (!changed) return;
        if (held) config.BurstHeldJobs.Add(job);
        else config.BurstHeldJobs.Remove(job);
        PluginInterface.SavePluginConfig(config);
    }

    // Called every frame: a job saved as held but not held in this session (left by an earlier session) is resumed
    // as soon as it is played and Wrath takes the command.
    private void BurstResumeTick()
    {
        if (config.BurstHeldJobs.Count == 0 || !ClientState.IsLoggedIn) return;
        var job = CurrentJob();
        if (job == 0 || heldJobs.Contains(job) || !config.BurstHeldJobs.Contains(job)) return;
        if (!CommandManager.ProcessCommand("/wrath burst custom resume")) return; // Wrath not loaded yet: try again
        NoteBurstHeld(false);
    }

    private void OnBurstCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "":
                SetBurstHeld(!isBurstHeld);
                break;
            case "hold" or "off":
                SetBurstHeld(true);
                break;
            case "go" or "on":
                SetBurstHeld(false);
                break;
            case "lock":
                config.BurstLocked = !config.BurstLocked;
                PluginInterface.SavePluginConfig(config);
                Chat.Print($"[MuteQoL] burst overlay {(config.BurstLocked ? "locked" : "unlocked: drag it into place")}.");
                break;
            case "bsfirst":
                config.BurstStabilizerFirst = !config.BurstStabilizerFirst;
                PluginInterface.SavePluginConfig(config);
                Chat.Print($"[MuteQoL] MCH: Barrel Stabilizer before Hypercharge {(config.BurstStabilizerFirst ? "on" : "off")}.");
                break;
            case "queen":
                config.BurstQueen = !config.BurstQueen;
                PluginInterface.SavePluginConfig(config);
                Chat.Print($"[MuteQoL] MCH: Queen timing (on GO, and waiting out TEA downtimes) {(config.BurstQueen ? "on" : "off")}.");
                break;
            case "mode":
                config.BurstHoldOnly = !config.BurstHoldOnly;
                PluginInterface.SavePluginConfig(config);
                Chat.Print($"[MuteQoL] burst overlay shows {(config.BurstHoldOnly ? "only while held" : "always")}.");
                break;
            default:
                Chat.Print("[MuteQoL] usage: /mburst [hold|off|go|on|lock|mode|bsfirst|queen]");
                break;
        }
    }

    // Always sends the explicit state, so a repeated or missed command can never leave badge and Wrath apart.
    private void SetBurstHeld(bool held)
    {
        NoteBurstHeld(held);
        if (held)
        {
            StabilizerFirstOnHold();
            QueenOnHold();
        }
        // Wrath only knows hold/disable and resume/enable here; anything else (on, off) silently toggles.
        var wrath = held ? "/wrath burst custom hold" : "/wrath burst custom resume";
        if (!CommandManager.ProcessCommand(wrath))
            Chat.PrintError("[MuteQoL] WrathCombo did not take the burst command; is it loaded?");
        else if (!held)
        {
            NoteBurstResumed();
            StabilizerFirstOnGo();
            QueenOnGo();
        }
    }

    // Combat jobs only (crafters 8-15 and gatherers 16-18 never see it). Inside a duty it always shows,
    // outside only while in combat or while held. Unlocked it always shows, so it can be moved.
    private bool BurstBadgeWanted()
    {
        if (ObjectTable.LocalPlayer is not { } me) return false;
        var job = me.ClassJob.RowId;
        if (job is >= 8 and <= 18) return false;
        var inDuty = Condition[ConditionFlag.BoundByDuty] || Condition[ConditionFlag.BoundByDuty56]
                     || Condition[ConditionFlag.BoundByDuty95];
        return inDuty || isBurstHeld || Condition[ConditionFlag.InCombat]; // a forgotten hold stays visible
    }

    private void DrawBurstIndicator()
    {
        if (!ClientState.IsLoggedIn || GameGui.GameUiHidden) return;
        if (config.BurstHoldOnly && !isBurstHeld && config.BurstLocked) return;
        if (config.BurstLocked && !BurstBadgeWanted()) return;

        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.AlwaysAutoResize
                    | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoSavedSettings
                    | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoCollapse;
        if (config.BurstLocked) flags |= ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoInputs;

        // BurstX is the badge's horizontal centre, so HOLD and GO grow to both sides around one point.
        // While the mouse is held the badge is left alone, so it can be dragged when unlocked.
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left) || config.BurstLocked) burstDragging = false;
        var dragging = burstDragging;
        if (!dragging)
            ImGui.SetNextWindowPos(new Vector2(config.BurstX, config.BurstY), ImGuiCond.Always, new Vector2(0.5f, 0f));
        ImGui.PushStyleColor(ImGuiCol.WindowBg, isBurstHeld ? HoldColor : GoColor);
        ImGui.PushStyleColor(ImGuiCol.Text, Vector4.One);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 5));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 6f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);

        if (ImGui.Begin("##MuteQoLBurst", flags))
        {
            ImGui.SetWindowFontScale(1.4f);
            // While unlocked in hold-only mode the "go" badge stays visible, so it can still be placed.
            ImGui.Text(isBurstHeld ? "BURST HOLD" : "BURST GO");
            if (!config.BurstLocked && ImGui.IsWindowHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left)) burstDragging = true;

            if (dragging)
            {
                var pos = ImGui.GetWindowPos();
                var center = pos.X + ImGui.GetWindowSize().X * 0.5f;
                if (center != config.BurstX || pos.Y != config.BurstY)
                {
                    config.BurstX = center;
                    config.BurstY = pos.Y;
                    burstMoved = true;
                }
            }
            else if (burstMoved)
            {
                burstMoved = false;
                PluginInterface.SavePluginConfig(config); // once, when the drag ends
            }
        }
        ImGui.End();

        ImGui.PopStyleVar(3);
        ImGui.PopStyleColor(2);
    }
}
