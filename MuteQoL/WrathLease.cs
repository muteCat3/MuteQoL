using System;
using System.Linq;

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
    private static readonly TimeSpan LeaseCheck = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LeaseRetry = TimeSpan.FromSeconds(5);

    private Guid? wrathLease;
    private string[] wrathOff = []; // what the lease switches off
    private DateTime wrathCheckAt;
    private DateTime wrathRetryAt;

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
            if (wrathOff.Length == 0 || now < wrathCheckAt) return;
            wrathCheckAt = now + LeaseCheck;
            if (!WrathPresetOn(wrathOff[0])) return; // still off; otherwise Wrath dropped the lease
        }

        ReleaseWrathLease();
        if (wanted.Length == 0 || now < wrathRetryAt) return;
        try
        {
            var lease = PluginInterface.GetIpcSubscriber<string, string, Guid?>("WrathCombo.RegisterForLease")
                .InvokeFunc(LeaseName, LeaseName);
            if (lease is { } id)
            {
                var set = PluginInterface.GetIpcSubscriber<Guid, string, bool, int>("WrathCombo.SetComboOptionState");
                foreach (var preset in wanted) set.InvokeFunc(id, preset, false);
                wrathLease = id;
                wrathOff = wanted;
                wrathCheckAt = now + LeaseCheck;
                return;
            }
        }
        catch (Exception e)
        {
            Log.Debug(e, "WrathCombo IPC is not available");
        }
        wrathRetryAt = now + LeaseRetry;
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
