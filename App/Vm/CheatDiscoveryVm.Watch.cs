using System.Globalization;
using R3Config.Lang;
using R3Config.Svc.Discovery;

namespace R3Config.Vm;

// R3-W inside the window: while the user plays, the stores the analysis found
// are watched and the one that really writes the value is named. It needs a boot
// started for it (slower: RPCS3's interpreter). Nothing is written to the game;
// a draft is shown only for a writer the watch proved, and is never applied.
internal sealed partial class CheatDiscoveryVm
{
    private const int WatchSeconds = 30;

    // Every armed store that writes other places costs a few stops before it is
    // let go, so the set is bounded. A writer outside it shows as a change no
    // armed store made, and then no draft is made.
    private const int MaxWatched = 64;

    private bool _forWatch;
    private IWriterWatch? _watch;
    private WriterWatchProgress? _watching;
    private PpuStoreCandidate[] _watchSet = [];
    private PpuStoreTarget[] _watchTargets = [];
    private int _matched;
    private string _verifyStatus = string.Empty;

    public AsyncCmd VerifyCmd { get; private set; } = null!;

    // Off in this version: on 2026-12-23 the check left a real game (Unreal
    // Tournament 3) standing still until RPCS3 was closed. The cause is not
    // proved, so the window offers neither the option nor the button. Without
    // the option no game starts with a debugger port.
    public static bool WatchOffered => false;

    // Chosen before the game starts.
    public bool ForWatch { get => _forWatch; set => Set(ref _forWatch, value); }

    public string VerifyStatus { get => _verifyStatus; private set => Set(ref _verifyStatus, value); }

    // Whether the connected game was started for the check by this window.
    public bool WatchReady => Connected && _watch is not null;

    public string VerifyHint => WatchReady
        ? UiText.Fmt("Discovery.Verify.Ready", WatchSeconds)
        : Get("Verify.NeedsBoot");

    private void CreateVerify() => VerifyCmd = new AsyncCmd(() => Operation = VerifyAsync(), CanVerify);

    private bool CanVerify() =>
        CanStart() && WatchReady && _step is not null && Selected is not null && _image is not null && _watchSet.Length > 0 &&
        _step.Result.Format.Width is 1 or 2 or 4 or 8;

    // Called when the connection is made: only the process the program started
    // for the check has the GDB server on the known port.
    private void ConnectWatch(GuestBootIdentity running)
    {
        EndWatch();
        if (_live?.Keep.Watch is { } boot && boot.IsOf(running) && _live.Watch(boot.Port) is { } watch)
        {
            _watch = watch;
        }

        ShowWatch();
    }

    internal void UseWatch(IWriterWatch watch)
    {
        EndWatch();
        _watch = watch;
        ShowWatch();
    }

    private void EndWatch()
    {
        _watch?.Dispose();
        _watch = null;
        ShowWatch();
    }

    private void ShowWatch()
    {
        OnChange(nameof(WatchReady));
        OnChange(nameof(VerifyHint));
        VerifyCmd.RaiseCan();
    }

    private Task VerifyAsync()
    {
        var shown = Status;
        return RunAsync(async (sweep, _, token) =>
        {
            var step = _step!;
            var row = Selected!;
            var image = _image!;
            var set = _watchSet;
            var targets = _watchTargets;
            var observed = Observed;
            var watch = _watch!;
            Status = Get("Verify.Play");
            VerifyStatus = string.Empty;
            var progress = new Progress<WriterWatchProgress>(value =>
            {
                if (Busy)
                {
                    _watching = value;
                    ShowProgressNow();
                }
            });
            WriterWatchReport report;
            try
            {
                report = await Task.Run(() => watch.RunAsync(new WriterWatchPlan(row.Address, step.Result.Format.Width, set, WatchSeconds), progress, token), token);
            }
            finally
            {
                _watching = null;
            }

            var consumers = await Task.Run(() => targets.SelectMany(target => PpuStoreAnalysis.Consumers(image, target, cancellationToken: token))
                .DistinctBy(item => item.Branch).ToArray(), token);
            return () =>
            {
                if (ReferenceEquals(Selected, row) && ReferenceEquals(_step, step) && sweep.Session.IsCurrent(step.Mark))
                {
                    ShowVerified(step, image, set, report, observed, consumers);
                }

                Status = shown;
            };
        });
    }

    private void ShowVerified(
        GuestSweepStep step, PpuCodeImage image, PpuStoreCandidate[] set, WriterWatchReport report, PpuValueChange observed,
        IReadOnlyList<PpuBranchConsumer> consumers)
    {
        var decision = PpuWriterDecision.Decide(report.Result, observed, requireConfirmed: true);
        var kind = PpuCheatClassifier.Classify(report.Result, decision, consumers);
        var writer = decision.Writer;
        var parts = new List<string>();
        DraftText = string.Empty;
        DraftStatus = Get("Draft.NotConfirmed");
        if (writer is not null && Instructions.FirstOrDefault(item => item.Candidate.Address == writer.StoreAddress) is { } confirmed)
        {
            SelectedInstruction = confirmed;
        }

        if (decision.DraftAllowed && set.FirstOrDefault(item => item.Address == writer!.StoreAddress) is { } candidate)
        {
            parts.Add(UiText.Fmt("Discovery.Verify.Confirmed", $"0x{candidate.Address:X8}", writer!.TargetHits, writer.ConfirmedWrites));
            if (kind.Draftable)
            {
                // What the store was seen to do, not what its code suggested.
                var seen = candidate with { Change = observed };
                var intent = Intent(seen);
                var made = PpuPatchDrafter.Draft(image, seen, intent, DraftName(intent), step.Title, writer);
                DraftText = made.Draft?.Yaml ?? string.Empty;
                DraftStatus = Get(made.Draft is null ? "Draft.Refused." + made.Refusal : "Draft.WriterConfirmed");
            }
        }
        else
        {
            parts.Add(Get("Verify.Refused." + decision.Refusal));
        }

        if (kind.Kind != PpuCheatKind.Unknown && !kind.Draftable)
        {
            parts.Add(Get("Verify.Kind." + kind.Kind));
        }

        if (_matched > set.Length)
        {
            parts.Add(UiText.Fmt("Discovery.Verify.Coverage", set.Length, _matched));
        }

        VerifyStatus = string.Join(" ", parts);
    }

    private static string WatchProgressText(WriterWatchProgress value) => UiText.Fmt(
        "Discovery.Verify.Progress",
        Math.Min(value.Seconds, value.Planned).ToString("0", CultureInfo.InvariantCulture),
        value.Planned,
        value.TargetWrites);

    private void ShowProgressNow()
    {
        OnChange(nameof(ProgressKnown));
        OnChange(nameof(ProgressPercent));
        OnChange(nameof(ProgressText));
    }
}
