using System;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace MuteQoL;

// WrathCombo's action blacklist: for the requested milliseconds an action is not ready as far as Wrath is concerned.
// Nothing is saved, its presets stay as they are, and a request runs out by itself once we stop asking. One owner for
// both MCH rules. Never reset early: Wrath could only clear the action for everyone who asked.
public sealed partial class Plugin
{
    private const uint Hypercharge = 17209;
    private const int BlockMs = 600;
    private static readonly TimeSpan BlockRefresh = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan BlockRetry = TimeSpan.FromSeconds(5);

    private (bool Stabilizer, bool Queen) wrathBlocked;
    private DateTime wrathBlockAt;

    // Called every frame; a newly started rule is asked for at once.
    private void WrathBlockTick()
    {
        if (!ClientState.IsLoggedIn) return;
        var wanted = (Stabilizer: StabilizerFirstWanted(), Queen: QueenWouldBeWasted());
        var now = DateTime.UtcNow;
        if (wanted == wrathBlocked && now < wrathBlockAt) return;
        wrathBlocked = wanted;
        wrathBlockAt = now + BlockRefresh;
        try
        {
            if (wanted.Stabilizer)
            {
                BlockInWrath(Hypercharge);
                BlockInWrath(Wildfire);
            }
            if (wanted.Queen) BlockInWrath(AutomatonQueen);
        }
        catch (Exception e)
        {
            Log.Debug(e, "WrathCombo IPC is not available");
            wrathBlockAt = now + BlockRetry;
        }
    }

    private static void BlockInWrath(uint actionId) =>
        PluginInterface.GetIpcSubscriber<ActionType, uint, int, object>("WrathCombo.ActionRequest.RequestBlacklist")
            .InvokeAction(ActionType.Action, actionId, BlockMs);
}
