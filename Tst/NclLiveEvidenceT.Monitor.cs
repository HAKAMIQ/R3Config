using System.IO;
using System.Windows.Threading;
using R3Config.Lang;
using R3Config.Mdl;
using R3Config.Svc;
using R3Config.Vm;

namespace R3Config.Tests;

// G11 P2: an unexpected failure inside the live watch. The evidence of the
// last good reading must be withdrawn, the failure must be shown, the watch
// must recover or end, and its task must never fault.
internal static partial class NclLiveEvidenceT
{
    private static void MonitorReportsAndRecoversFromFailures(Dispatcher dispatcher, string root)
    {
        var log = Path.Combine(root, "monitor-fault.log");
        var (serial, version, hash, _) = Identities[0];
        File.WriteAllText(log, Head(serial, version) + Boot(hash));
        var host = new ScriptedHost();

        // A transient failure: reported once, then a good reading follows.
        var states = new List<NclLiveSessionState>();
        var faults = new List<string>();
        host.Query = call => call == 2
            ? throw new InvalidOperationException("transient probe failure")
            : new NclRunningState(true, DateTime.UtcNow.AddSeconds(-30)) { ProcessId = 7 };
        var monitor = Monitor(host, log, tick =>
        {
            states.Add(tick.Snapshot.State);
            return states.Count < 3;
        }, ex => faults.Add(ex.Message));
        monitor.Start();
        Assert(WaitFor(dispatcher, () => monitor.Loop.IsCompleted), "The watch must end when its handler asks for it.");
        Assert(faults.SequenceEqual(["transient probe failure"]) &&
               states.SequenceEqual(Enumerable.Repeat(NclLiveSessionState.Verified, 3)),
            "A transient failure is reported once and the watch recovers: " + string.Join(",", states) + " / " + string.Join(",", faults));

        // A permanent failure ends the watch after a bounded number of
        // attempts; the task completes normally and a restart works.
        faults.Clear();
        host.Reset();
        host.Query = _ => throw new InvalidOperationException("permanent probe failure");
        monitor = Monitor(host, log, _ => true, ex => faults.Add(ex.Message));
        monitor.Start();
        Assert(WaitFor(dispatcher, () => monitor.Loop.IsCompleted), "A permanent failure must end the watch.");
        Assert(monitor.Loop.IsCompletedSuccessfully && !monitor.IsWatching &&
               faults.Count == NclLiveEvidenceMonitor.MaxFailures &&
               monitor.LastFault?.Message == "permanent probe failure",
            "The failure is kept and the loop task never faults: " + faults.Count);

        // A handler that throws while the failure is reported does not fault
        // the loop either; both causes are kept.
        host.Reset();
        monitor = Monitor(host, log, _ => true, _ => throw new InvalidOperationException("handler failure"));
        monitor.Start();
        Assert(WaitFor(dispatcher, () => monitor.Loop.IsCompleted) && monitor.Loop.IsCompletedSuccessfully &&
               monitor.LastFault is AggregateException { InnerExceptions.Count: 2 },
            "A failing failure handler must not fault the watch.");

        // A tick handler that throws is a failure like any other.
        faults.Clear();
        host.Reset();
        host.Query = _ => new NclRunningState(true, DateTime.UtcNow.AddSeconds(-30)) { ProcessId = 7 };
        monitor = Monitor(host, log, _ => throw new InvalidOperationException("tick failure"), ex => faults.Add(ex.Message));
        monitor.Start();
        Assert(WaitFor(dispatcher, () => monitor.Loop.IsCompleted) &&
               faults.Count == NclLiveEvidenceMonitor.MaxFailures && faults.All(item => item == "tick failure"),
            "A failing tick handler must be reported, not swallowed.");

        // Shut down while a reading is failing: nothing is reported to a
        // closed dialog.
        faults.Clear();
        host.Reset();
        NclLiveEvidenceMonitor? closing = null;
        host.Query = _ =>
        {
            closing!.Shutdown();
            throw new InvalidOperationException("failure during shutdown");
        };
        closing = Monitor(host, log, _ => true, ex => faults.Add(ex.Message));
        closing.Start();
        Assert(WaitFor(dispatcher, () => closing.Loop.IsCompleted) && closing.Loop.IsCompletedSuccessfully &&
               faults.Count == 0 && !closing.IsWatching,
            "A failure that arrives with the shutdown must stay silent and end the loop.");
        closing.Start();
        Assert(closing.Loop.IsCompleted, "A shut down monitor must not start again.");
    }

    private static void DialogWithdrawsEvidenceWhenTheWatchFails(Dispatcher dispatcher, string root)
    {
        var identity = FindEligibleIdentity(dispatcher, root);
        using var rig = OpenEligible(dispatcher, root, identity, "fault-dialog", null) ??
            throw new InvalidOperationException("The fault fixture is not eligible.");
        var vm = rig.Vm;
        NclEvidenceDialogT.Pump(dispatcher, RunPreview(vm));
        Assert(vm.HasPreview && vm.EligibleRunKeys.Count == 1, "The fault fixture needs a published preview: " + vm.PreviewStatus);

        var started = rig.Env.Main.Rpcs3StartedUtc!;
        var failing = true;
        rig.Env.Main.Rpcs3StartedUtc = () => failing
            ? throw new InvalidOperationException("identity probe failed")
            : started();
        Assert(WaitFor(dispatcher, () => vm.RunKeys.Count == 0 && !vm.HasPreview),
            "A failed reading after a verified one must withdraw the run key and the preview.");
        Assert(vm.EligibleRunKeys.Count == 0 && vm.SelectedRunKey is null &&
               !vm.PreviewCmd.CanRun(null) && !vm.ApplyCmd.CanRun(null),
            "No eligibility may outlive a failed reading.");
        Assert(vm.LiveStatus == UiText.Fmt("Patch.Ncl.Live.ReadError", "identity probe failed") &&
               vm.EvidenceHint == vm.LiveStatus,
            "The failure must be shown: " + vm.LiveStatus);
        Assert(WaitFor(dispatcher, () => vm.LiveLoop.IsCompleted) && vm.LiveLoop.IsCompletedSuccessfully &&
               vm.LiveFault is InvalidOperationException,
            "The watch ends without a faulted task.");

        // The manual refresh survives the same failure, then recovers.
        vm.EvidenceRefreshCmd.Execute(null);
        Assert(WaitFor(dispatcher, () => vm.LiveLoop.IsCompleted) && vm.LiveLoop.IsCompletedSuccessfully &&
               vm.RunKeys.Count == 0 && vm.EligibleRunKeys.Count == 0 && !vm.PreviewCmd.CanRun(null) &&
               vm.LiveStatus == UiText.Fmt("Patch.Ncl.Live.ReadError", "identity probe failed"),
            "A refresh whose process probe still fails proves nothing and ends again: " + vm.LiveStatus);
        failing = false;
        vm.EvidenceRefreshCmd.Execute(null);
        Assert(WaitFor(dispatcher, () => vm.RunKeys.Count == 1 && vm.EligibleRunKeys.Count == 1 && !vm.IsBusy),
            "The refresh must measure the running boot again: " + vm.LiveStatus);
        Assert(!vm.HasPreview && vm.LiveStatus == UiText.Fmt("Patch.Ncl.Live.Verified", identity.Serial, identity.Version),
            "Recovered evidence needs a fresh preview: " + vm.LiveStatus);
    }

    private static NclLiveEvidenceMonitor Monitor(
        ScriptedHost host,
        string log,
        Func<NclLiveTick, bool> onTick,
        Action<Exception> onFault) =>
        new(
            host,
            () => (Identities[0].Serial, Identities[0].Version, log),
            () => false,
            onTick,
            Tick,
            onFault: onFault);

    // A host that only answers the process query.
    private sealed class ScriptedHost : INclEvidenceHost
    {
        private int _calls;

        public Func<int, NclRunningState> Query { get; set; } = _ => default;

        public bool IsBusy => false;

        public bool IsRpcs3Running => true;

        public bool ShowLaunch => false;

        public bool ShowCapture => false;

        public bool ShowRefresh => false;

        public string Hint => string.Empty;

        public string CaptureStatus => string.Empty;

        public RelayCmd LaunchCmd { get; } = new(() => { });

        public AsyncCmd CaptureCmd { get; } = new(() => Task.CompletedTask);

        public AsyncCmd RefreshCmd { get; } = new(() => Task.CompletedTask);

        public event EventHandler? StateChanged
        {
            add { }
            remove { }
        }

        public event EventHandler? EvidenceRefreshed
        {
            add { }
            remove { }
        }

        public void Reset() => _calls = 0;

        public NclRunningState QueryRunning() => Query(++_calls);

        public bool IsBoundTo(string serial, string? version) => false;

        public Rpcs3GameDescriptor? FindGame(string serial, string? version) => null;

        public void SetEvidenceDemand(bool demanded)
        {
        }
    }
}
