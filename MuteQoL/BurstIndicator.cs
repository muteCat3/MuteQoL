using System.Numerics;
using Dalamud.Bindings.ImGui;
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

    private bool isBurstHeld;

    private void RegisterBurst()
    {
        CommandManager.AddHandler(BurstCommand, new CommandInfo(OnBurstCommand)
        {
            HelpMessage = "/mburst toggles burst hold, /mburst hold|off, /mburst go|on, /mburst lock (overlay), /mburst mode (always / hold only).",
        });
        PluginInterface.UiBuilder.Draw += DrawBurstIndicator;
    }

    private void UnregisterBurst()
    {
        PluginInterface.UiBuilder.Draw -= DrawBurstIndicator;
        CommandManager.RemoveHandler(BurstCommand);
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
            case "mode":
                config.BurstHoldOnly = !config.BurstHoldOnly;
                PluginInterface.SavePluginConfig(config);
                Chat.Print($"[MuteQoL] burst overlay shows {(config.BurstHoldOnly ? "only while held" : "always")}.");
                break;
            default:
                Chat.Print("[MuteQoL] usage: /mburst [hold|off|go|on|lock|mode]");
                break;
        }
    }

    // Always sends the explicit state, so a repeated or missed command can never leave badge and Wrath apart.
    private void SetBurstHeld(bool held)
    {
        isBurstHeld = held;
        var wrath = held ? "/wrath burst custom disable" : "/wrath burst custom enable";
        if (!CommandManager.ProcessCommand(wrath))
            Chat.PrintError("[MuteQoL] WrathCombo did not take the burst command; is it loaded?");
    }

    private void DrawBurstIndicator()
    {
        if (!ClientState.IsLoggedIn || GameGui.GameUiHidden) return;
        if (config.BurstHoldOnly && !isBurstHeld && config.BurstLocked) return;

        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.AlwaysAutoResize
                    | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoSavedSettings
                    | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoCollapse;
        if (config.BurstLocked) flags |= ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoInputs;

        ImGui.SetNextWindowPos(new Vector2(config.BurstX, config.BurstY), ImGuiCond.Appearing);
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

            var pos = ImGui.GetWindowPos();
            if (!config.BurstLocked && !ImGui.IsMouseDown(ImGuiMouseButton.Left)
                && (pos.X != config.BurstX || pos.Y != config.BurstY))
            {
                config.BurstX = pos.X;
                config.BurstY = pos.Y;
                PluginInterface.SavePluginConfig(config);
            }
        }
        ImGui.End();

        ImGui.PopStyleVar(3);
        ImGui.PopStyleColor(2);
    }
}
