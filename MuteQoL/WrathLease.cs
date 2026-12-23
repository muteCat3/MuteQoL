using System;
using System.Linq;
using System.Threading.Tasks;

namespace MuteQoL;

// WrathCombo's IPC lease switches presets off on top of the saved settings: nothing is written to Wrath's config, its
// hold, resume and toggle commands do not undo it, and Wrath drops it on reload, job change and when this plugin
// unloads. One owner for both MCH rules: the lease always holds exactly what is wanted right now.
public sealed unsafe partial class Plugin
{
    private const string LeaseName = "MuteQoL"; // must be the plugin's internal name
    private const string HyperchargePreset = "MCH_ST_Adv_Hypercharge";
    private const string WildfirePreset = "MCH_ST_Adv_WildFire";
    private const string QueenPreset = "MCH_ST_Adv_TurretQueen";
    private const string StabilizerPreset = "MCH_ST_Adv_Stabilizer";
    private const int SetOkayWorking = 1; // Wrath's SetResult: 0 and 1 are success
    private static readonly TimeSpan LeaseCheck = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LeaseRetry = TimeSpan.FromSeconds(5);

    private Guid? wrathLease;
    private string[] wrathOff = []; // what the lease switches off
    private DateTime wrathCheckAt;
    private DateTime wrathRetryAt;
    private Task? wrathWarmup;

    // Called every frame.
    private void WrathLeaseTick()
    {
        if (!ClientState.IsLoggedIn) return;
        var stabilizer = StabilizerFirstWanted();
        var queen = QueenWouldBeWasted();
        string[] wanted = (stabilizer, queen) switch
        {
            (true, true) => [HyperchargePreset, WildfirePreset, QueenPreset],
            (true, false) => [HyperchargePreset, WildfirePreset],
            (false, true) => [QueenPreset],
            _ => [],
        };

        var now = DateTime.UtcNow;
        if (wanted.SequenceEqual(wrathOff))
        {
            wrathWarmup = null;
            if (wrathOff.Length == 0 || now < wrathCheckAt) return;
            wrathCheckAt = now + LeaseCheck;
            if (!WrathPresetOn(wrathOff[0])) return; // still off
            ReleaseWrathLease(); // Wrath dropped it: take a new one
        }

        if (wanted.Length == 0)
        {
            ReleaseWrathLease();
            return;
        }
        if (now < wrathRetryAt) return;
        // The old lease stays until the new one can be taken without blocking the game.
        wrathWarmup ??= Task.Run(WarmWrathStatus);
        if (!wrathWarmup.IsCompleted) return;
        wrathWarmup = null;
        ReleaseWrathLease();
        try
        {
            var lease = PluginInterface.GetIpcSubscriber<string, string, Guid?>("WrathCombo.RegisterForLease")
                .InvokeFunc(LeaseName, LeaseName);
            if (lease is { } id)
            {
                var set = PluginInterface.GetIpcSubscriber<Guid, string, bool, int>("WrathCombo.SetComboOptionState");
                wrathLease = id;
                if (wanted.All(preset => set.InvokeFunc(id, preset, false) <= SetOkayWorking))
                {
                    wrathOff = wanted;
                    wrathCheckAt = now + LeaseCheck;
                    return;
                }
                ReleaseWrathLease(); // refused: never keep half a set
            }
        }
        catch (Exception e)
        {
            Log.Debug(e, "WrathCombo IPC is not available");
        }
        wrathRetryAt = now + LeaseRetry;
    }

    // Wrath asks its online kill switch inside register and set, on the calling thread, once every 45 minutes, and waits
    // up to 5 s for the answer. This set names no lease, so it changes nothing and takes that wait on a worker thread.
    private void WarmWrathStatus()
    {
        try
        {
            PluginInterface.GetIpcSubscriber<Guid, string, bool, int>("WrathCombo.SetComboOptionState")
                .InvokeFunc(Guid.Empty, QueenPreset, false);
        }
        catch (Exception)
        {
            // Wrath is not loaded: the real call reports it.
        }
    }

    private void ReleaseWrathLease()
    {
        if (wrathLease is not { } id) return;
        wrathLease = null;
        wrathOff = [];
        try
        {
            PluginInterface.GetIpcSubscriber<Guid, object>("WrathCombo.ReleaseControl").InvokeAction(id);
        }
        catch (Exception e)
        {
            Log.Debug(e, "WrathCombo IPC is not available");
        }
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
}
