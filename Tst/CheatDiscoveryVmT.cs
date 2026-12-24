using System.IO;
using System.Windows.Threading;
using R3Config.Lang;
using R3Config.PineHelper;
using R3Config.Svc.Discovery;
using R3Config.Vm;

namespace R3Config.Tests;

// The Debug discovery window's view model: B2 (choices changed during a scan),
// session changes, errors, closing, and the same workflow through the bridge.
internal static class CheatDiscoveryVmT
{
    public static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "R3DiscoveryVm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var language = UiText.CurLang;
        try
        {
            UiText.SetLang(UiText.EnLang);
            OnDispatcher(dispatcher =>
            {
                PumpSettles(dispatcher);
                Workflow(dispatcher);
                ChoicesChangedDuringScan(dispatcher);
                Goals(dispatcher);
                Failures(dispatcher);
                Closing(dispatcher);
                ThroughBridge(dispatcher, root);
                LiveGame(dispatcher, root);
                DynamicMemory(dispatcher, root);
                DiscoveryLaunchT.Run(dispatcher, root);
            });
            OnDispatcher(dispatcher => DiscoverySessionT.Run(dispatcher, root));
            Numbers();
            Strings();
        }
        finally
        {
            UiText.SetLang(language);
            Directory.Delete(root, true);
        }

        Console.WriteLine("B2/E PASS: scan workflow, changed choices, session loss, failures, closing, bridge source, live game, launch and numbers.");
    }

    // The tests press a command again right after Pump. WPF runs the command's
    // own end as a later message, so Pump must not return before it.
    private static void PumpSettles(Dispatcher dispatcher)
    {
        for (var round = 0; round < 2000; round++)
        {
            var operation = Task.CompletedTask;
            var command = new AsyncCmd(() => operation = YieldOnce());
            command.Execute(null);
            NclEvidenceDialogT.Pump(dispatcher, operation);
            Assert(command.CanRun(null), "The command is available again after Pump; round " + round);
        }

        static async Task YieldOnce() => await Task.Run(() => { });
    }

    private static void Workflow(Dispatcher dispatcher)
    {
        var vm = new CheatDiscoveryVm();
        Assert(vm.FirstCmd.CanRun(null) && !vm.NextCmd.CanRun(null) && !vm.CancelCmd.CanRun(null) && !vm.PointerCmd.CanRun(null) &&
               vm.SessionIdentity.Length == 0 && vm.ExportPreview.Length == 0, "Nothing is claimed before the first scan.");
        foreach (var type in new[]
                 {
                     MemoryValueType.Unsigned8, MemoryValueType.Unsigned16, MemoryValueType.Unsigned32,
                     MemoryValueType.Unsigned64, MemoryValueType.SinglePrecision, MemoryValueType.DoublePrecision
                 })
        {
            vm.ValueType = vm.ValueTypes.Single(item => item.Type == type);
            Assert(vm.Candidates.Length == 0 && !vm.NextCmd.CanRun(null), "Another type starts over.");
            var fresh = new CheatDiscoveryVm { ValueType = vm.ValueType };
            Scan(dispatcher, fresh, MemoryScanKind.Unknown, first: true);
            Assert(fresh.Candidates.Length > 1, "Unknown first scan of " + type);
            Scan(dispatcher, fresh, MemoryScanKind.Decreased);
            Scan(dispatcher, fresh, MemoryScanKind.Unchanged);
            Scan(dispatcher, fresh, MemoryScanKind.Decreased);
            Assert(fresh.Candidates.Length >= 1 && fresh.Selected is not null && fresh.Status.Contains("Scan 4", StringComparison.Ordinal),
                type + " narrows over four scans: " + fresh.Status);
        }

        // The same value as the guest's own bytes.
        vm = new CheatDiscoveryVm { HexInput = true, Operand = "0000001E" };
        Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
        Assert(vm.Candidates.Length == 2 && vm.Candidates[0].Display.EndsWith("30   (0000001E)", StringComparison.Ordinal),
            "Hex input finds the same addresses and rows show the number: " + vm.Status);

        vm = new CheatDiscoveryVm();
        vm.Operand = "30";
        Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
        Assert(vm.Candidates.Length == 2, "Two addresses hold the value: " + vm.Status);
        Scan(dispatcher, vm, MemoryScanKind.Decreased);
        Scan(dispatcher, vm, MemoryScanKind.Unchanged);
        Scan(dispatcher, vm, MemoryScanKind.Decreased);
        Assert(vm.Candidates.Single().Address == 0x3000_0410 &&
               vm.EvidenceDetail.StartsWith(UiText.GetText("Discovery.Confidence.Located"), StringComparison.Ordinal),
            "One address is isolated: " + vm.EvidenceDetail);
        Assert(vm.SessionIdentity.Contains("TEST00000", StringComparison.Ordinal) &&
               vm.SessionIdentity.Contains("SyntheticFixture", StringComparison.Ordinal), vm.SessionIdentity);
        Assert(vm.ExportPreview.Contains("\"Located\"", StringComparison.Ordinal) &&
               vm.ExportPreview.Contains("not verified on a real game", StringComparison.Ordinal), "The preview is evidence, not a cheat.");
        vm.PointerCmd.Execute(null);
        NclEvidenceDialogT.Pump(dispatcher, vm.Operation);
        Assert(vm.Pointers.Length == 1 && vm.SelectedPointer is null, "The pointer is a candidate: " + vm.Status);
        vm.SelectedPointer = vm.Pointers[0];
        Assert(vm.ExportPreview.Contains("\"RuntimeExecutionRequired\"", StringComparison.Ordinal), "A pointer stays evidence.");
        Scan(dispatcher, vm, MemoryScanKind.Unchanged);
        Assert(vm.Pointers.Length == 0, "Pointers belong to the snapshot they were found in.");
        Stages(dispatcher, vm);
        Analysis(dispatcher);
    }

    // One address left: pointer, code, leading store and a draft, by themselves.
    private static void Analysis(Dispatcher dispatcher)
    {
        var plain = new CheatDiscoveryVm { Operand = "30" };
        Scan(dispatcher, plain, MemoryScanKind.Exact, first: true);
        Scan(dispatcher, plain, MemoryScanKind.Decreased);
        Assert(plain.Candidates.Length == 1 && plain.Instructions.Length == 0 && !plain.AnalyzeCmd.CanRun(null),
            "Without the game's code there is nothing to analyse.");

        var vm = new CheatDiscoveryVm(DiscoveryFixture.Create(true, out var fixture)) { Operand = "30" };
        vm.Goal = vm.Goals.Single(goal => goal.Goal == DiscoveryGoal.Ammo);
        vm.Operand = "30";
        Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
        Assert(vm.Candidates.Length == 2 && vm.Instructions.Length == 0, "Two addresses: no analysis yet.");
        Scan(dispatcher, vm, MemoryScanKind.Decreased);
        Assert(vm.Candidates.Length == 1 && vm.Instructions.FirstOrDefault()?.Candidate.Address == 0x0001_0008 &&
               vm.SelectedInstruction == vm.Instructions[0] && vm.Pointers.Length == 1,
            "The store of the counter leads without another click: " + vm.Status);
        Assert(vm.DraftText.Contains("[ be32, 0x00010008, 0x60000000 ]", StringComparison.Ordinal) &&
               vm.DraftText.Contains("0x00010008=0x90690010", StringComparison.Ordinal) &&
               vm.DraftText.Contains("Ammunition does not decrease (R3Config draft)", StringComparison.Ordinal) &&
               vm.DraftStatus.StartsWith(UiText.GetText("Discovery.Draft.Unverified"), StringComparison.Ordinal),
            "The draft names its original word and says it is untried: " + vm.DraftStatus);
        Assert(vm.InstructionDetail.Contains(UiText.GetText("Discovery.Reason.SameSlotLoaded"), StringComparison.Ordinal) &&
               vm.AnalysisStatus.Contains("0x00010008", StringComparison.Ordinal), "The reasons are shown: " + vm.AnalysisStatus);

        // Two exact numbers show the direction like Decreased does.
        var fallen = vm.Candidates[0].Display.Split((char[])[' '], StringSplitOptions.RemoveEmptyEntries)[1];
        var typed = new CheatDiscoveryVm(DiscoveryFixture.Create(true, out _)) { Operand = "30" };
        Scan(dispatcher, typed, MemoryScanKind.Exact, first: true);
        typed.Operand = fallen;
        Scan(dispatcher, typed, MemoryScanKind.Exact);
        Assert(int.Parse(fallen, System.Globalization.CultureInfo.InvariantCulture) < 30 && typed.Candidates.Length == 1 && typed.DraftText.Length > 0 &&
               typed.InstructionDetail == vm.InstructionDetail, $"30 and then {fallen} is a falling value: " + typed.InstructionDetail);

        // Another row clears the analysis; the button repeats it.
        vm.Selected = null;
        Assert(vm.Instructions.Length == 0 && vm.DraftText.Length == 0 && !vm.AnalyzeCmd.CanRun(null), "No row, no analysis.");
        vm.Selected = vm.Candidates[0];
        vm.AnalyzeCmd.Execute(null);
        NclEvidenceDialogT.Pump(dispatcher, vm.Operation);
        Assert(vm.Instructions.Length == 1 && vm.DraftText.Length > 0, "The button analyses the selected row: " + vm.Status);
        Assert(vm.AnalysisStatus.StartsWith(UiText.Fmt("Discovery.Analysis.OneBoot", 1), StringComparison.Ordinal) && fixture.CodeReads == 1,
            $"The same boot never confirms its own pointer, and its code is read once ({fixture.CodeReads}): " + vm.AnalysisStatus);

        // A new boot: its code is read again, and the pointer found once more is confirmed.
        fixture.Reboot();
        vm.NewCmd.Execute(null);
        vm.Operand = "30";
        Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);

        Scan(dispatcher, vm, MemoryScanKind.Decreased);
        Assert(vm.Instructions.Length == 1 && fixture.CodeReads == 2 &&
               vm.AnalysisStatus.StartsWith(UiText.Fmt("Discovery.Analysis.Confirmed", 1, 1), StringComparison.Ordinal),
            $"Code of an ended boot is not used again ({fixture.CodeReads} reads): " + vm.AnalysisStatus);
        Verify(dispatcher, vm);
        MorePlaces(dispatcher);
    }

    // Only four places are analysed. The user is told when there are more, and
    // is not told anything when all of them were analysed.
    private static void MorePlaces(Dispatcher dispatcher)
    {
        foreach (var (others, told) in new[] { (3, false), (5, true) })
        {
            var vm = new CheatDiscoveryVm(DiscoveryFixture.Create(true, out var fixture)) { Operand = "30" };
            fixture.OtherPlaces = others;
            Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
            Scan(dispatcher, vm, MemoryScanKind.Decreased);
            Assert(vm.Instructions.Length > 0 && vm.AnalysisStatus.StartsWith(UiText.Fmt("Discovery.Analysis.OneBoot", others + 1), StringComparison.Ordinal) &&
                   vm.AnalysisStatus.Contains(UiText.Fmt("Discovery.Analysis.Places", others + 1, 4), StringComparison.Ordinal) == told,
                $"With {others + 1} places the analysis {(told ? "says" : "does not say")} that some were left out: " + vm.AnalysisStatus);
        }
    }

    // The watch decides about the draft: a proved writer keeps it, anything else
    // withdraws it and says why.
    private static void Verify(Dispatcher dispatcher, CheatDiscoveryVm vm)
    {
        Assert(!vm.WatchReady && !vm.VerifyCmd.CanRun(null) && vm.VerifyHint == UiText.GetText("Discovery.Verify.NeedsBoot"),
            "A game that was not started for the check offers none.");
        var watch = new FakeWatch();
        vm.UseWatch(watch);
        Assert(vm.WatchReady && vm.VerifyCmd.CanRun(null), "With a watch the check is offered.");
        var writer = new PpuWriterEvidence(0x0001_0008, 0x90690010, 3, 0, [], PpuWriteEffect.Decrease, null, false, ConfirmedWrites: 2, Shape: PpuWriteShape.Step);
        Check(Report(writer));
        Assert(watch.Plan is { Target: 0x3000_0410, Width: 4 } plan && plan.Candidates.Any(item => item.Address == 0x0001_0008), "The selected value and the found stores are watched.");
        Assert(vm.VerifyStatus == UiText.Fmt("Discovery.Verify.Confirmed", "0x00010008", 3, 2) && vm.DraftText.Contains("0x00010008", StringComparison.Ordinal) &&
               vm.DraftStatus == UiText.GetText("Discovery.Draft.WriterConfirmed"), "A proved writer is drafted: " + vm.VerifyStatus);

        Check(Report(writer with { OtherHits = 4, OtherAddresses = [0x3000_0000] }));
        Assert(vm.DraftText.Length == 0 && vm.VerifyStatus.StartsWith(UiText.GetText("Discovery.Verify.Refused.SharedStore"), StringComparison.Ordinal) &&
               vm.DraftStatus == UiText.GetText("Discovery.Draft.NotConfirmed"), "A shared store withdraws the draft: " + vm.VerifyStatus);
        Check(Report());
        Assert(vm.DraftText.Length == 0 && vm.VerifyStatus.StartsWith(UiText.GetText("Discovery.Verify.Refused.NoWriterSeen"), StringComparison.Ordinal), "No write, no draft: " + vm.VerifyStatus);
        Check(Report(writer) with { Result = Report(writer).Result with { Unexplained = new PpuUnexplainedChanges(1, 0, 0) } });
        Assert(vm.DraftText.Length == 0 && vm.VerifyStatus == UiText.GetText("Discovery.Verify.Refused.UnwatchedWriter"), "An unseen writer refuses the draft: " + vm.VerifyStatus);

        watch.Next = () => throw new WriterWatchException(WriterWatchError.IdentityMismatch, "synthetic");
        vm.VerifyCmd.Execute(null);
        NclEvidenceDialogT.Pump(dispatcher, vm.Operation);
        Assert(vm.Status == UiText.GetText("Discovery.Verify.Error.IdentityMismatch") && vm.VerifyStatus.Length == 0 && !vm.Busy, "A failed check shows no result: " + vm.Status);

        watch.Next = null;
        vm.VerifyCmd.Execute(null);
        Assert(vm.Busy && vm.Status == UiText.GetText("Discovery.Verify.Play") && vm.CancelCmd.CanRun(null), "The user is told to play: " + vm.Status);
        vm.CancelCmd.Execute(null);
        NclEvidenceDialogT.Pump(dispatcher, vm.Operation);
        Assert(vm.Status == UiText.GetText("Discovery.Canceled") && vm.VerifyStatus.Length == 0, "Cancelled: " + vm.Status);
        vm.Close();
        Assert(watch.Disposed && !vm.VerifyCmd.CanRun(null), "Closing the window ends the watch.");

        void Check(WriterWatchReport report)
        {
            watch.Next = () => report;
            vm.VerifyCmd.Execute(null);
            NclEvidenceDialogT.Pump(dispatcher, vm.Operation);
        }

        static WriterWatchReport Report(params PpuWriterEvidence[] writers) => new(
            new PpuWatchResult(writers.Length == 0 ? PpuWriteVerdict.NoWriterSeen : PpuWriteVerdict.OneWriter, writers, [], writers.Length * 3), 1, 30, 27);
    }

    // Next: the next round's outcome; null waits for a cancel.
    private sealed class FakeWatch : IWriterWatch
    {
        public Func<WriterWatchReport>? Next { get; set; }

        public WriterWatchPlan? Plan { get; private set; }

        public bool Disposed { get; private set; }

        public async Task<WriterWatchReport> RunAsync(WriterWatchPlan plan, IProgress<WriterWatchProgress>? progress, CancellationToken cancellationToken)
        {
            Plan = plan;
            progress?.Report(new WriterWatchProgress(1, 1, 1, 1, plan.Seconds));
            if (Next is { } next)
            {
                return next();
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }

        public void Dispose() => Disposed = true;
    }

    // Each stage offers only the filters the engine accepts there.
    private static void Stages(Dispatcher dispatcher, CheatDiscoveryVm vm)
    {
        Assert(vm.HasTrace && vm.StageFilters.All(item => item.Kind != MemoryScanKind.Unknown) && vm.NewCmd.CanRun(null), "After a scan only refinements are offered.");
        vm.NewCmd.Execute(null);
        Assert(!vm.HasTrace && vm.Candidates.Length == 0 && !vm.NewCmd.CanRun(null) && !vm.NextCmd.CanRun(null) && vm.FirstCmd.CanRun(null) &&
               vm.StageFilters.Select(item => item.Kind).SequenceEqual(
                   [MemoryScanKind.Unknown, MemoryScanKind.Exact, MemoryScanKind.GreaterThan, MemoryScanKind.LessThan, MemoryScanKind.Between]) &&
               vm.StageFilters.Contains(vm.Filter) && vm.NeedsOperand && !vm.NeedsUpper,
            "A new scan starts over: " + vm.Filter.Kind);
        vm.Filter = vm.Filters.Single(item => item.Kind == MemoryScanKind.Between);
        Assert(vm.NeedsOperand && vm.NeedsUpper, "A range needs both limits.");
        vm.ValueType = vm.ValueTypes.Single(item => item.Type == MemoryValueType.BytePattern);
        Assert(vm.StageFilters.Select(item => item.Kind).SequenceEqual([MemoryScanKind.Unknown, MemoryScanKind.Exact]), "A pattern has no order.");
        vm.Operand = "00 1E 00 00 00 1E";
        Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
        Assert(vm.HasTrace && vm.Status.StartsWith("Scan ", StringComparison.Ordinal), "A pattern may have any length: " + vm.Status);
        Scan(dispatcher, vm, MemoryScanKind.Unchanged);
        Assert(vm.Status.StartsWith("Scan ", StringComparison.Ordinal), "Its refinement keeps the length: " + vm.Status);
    }

    private static void Numbers()
    {
        foreach (var (type, text, hex) in new[]
                 {
                     (MemoryValueType.Unsigned8, "255", "FF"), (MemoryValueType.Signed8, "-1", "FF"),
                     (MemoryValueType.Unsigned16, "258", "0102"), (MemoryValueType.Signed16, "-2", "FFFE"),
                     (MemoryValueType.Unsigned32, "100", "00000064"), (MemoryValueType.Signed32, "-2147483648", "80000000"),
                     (MemoryValueType.Unsigned64, "18446744073709551615", "FFFFFFFFFFFFFFFF"),
                     (MemoryValueType.Signed64, "-9223372036854775808", "8000000000000000"),
                     (MemoryValueType.SinglePrecision, "87.5", "42AF0000"), (MemoryValueType.DoublePrecision, "-0.5", "BFE0000000000000")
                 })
        {
            Assert(MemoryValueText.TryParse(type, text, out var bytes) && Convert.ToHexString(bytes) == hex, $"{type} {text} is big-endian {hex}.");
            Assert(MemoryValueText.Format(type, bytes) == text, $"{type} {hex} reads back as {text}.");
        }

        Assert(MemoryValueText.TryParse(MemoryValueType.Unsigned32, "\u0661\u0660\u0660", out var arabic) && Convert.ToHexString(arabic) == "00000064" &&
               MemoryValueText.TryParse(MemoryValueType.SinglePrecision, "\u06F1\u066B\u06F5", out _), "Arabic digits are numbers too.");
        foreach (var (type, text) in new[]
                 {
                     (MemoryValueType.Unsigned8, "256"), (MemoryValueType.Unsigned8, "-1"), (MemoryValueType.Signed8, "128"),
                     (MemoryValueType.Signed16, "-32769"), (MemoryValueType.Unsigned32, "1.5"), (MemoryValueType.Unsigned32, "1,000"),
                     (MemoryValueType.Unsigned64, "18446744073709551616"), (MemoryValueType.SinglePrecision, "1e99"),
                     (MemoryValueType.DoublePrecision, "NaN"), (MemoryValueType.BytePattern, "1"), (MemoryValueType.Signed64, "")
                 })
        {
            Assert(!MemoryValueText.TryParse(type, text, out var bytes) && bytes.Length == 0, $"'{text}' is no {type}.");
        }
    }

    // B2: the result of a scan whose choices changed is never shown.
    private static void ChoicesChangedDuringScan(Dispatcher dispatcher)
    {
        foreach (var (name, change, keepsTrace) in new (string, Action<CheatDiscoveryVm>, bool)[]
                 {
                     ("value type", vm => vm.ValueType = vm.ValueTypes.Single(item => item.Type == MemoryValueType.Signed16), false),
                     ("filter", vm => vm.Filter = vm.Filters.Single(item => item.Kind == MemoryScanKind.Increased), true),
                     ("operand", vm => vm.Operand = "00000001", true),
                     ("upper bound", vm => vm.Upper = "00000002", true)
                 })
        {
            foreach (var first in new[] { true, false })
            {
                var gate = new GatedSource();
                var vm = new CheatDiscoveryVm(gate.Source);
                Scan(dispatcher, vm, MemoryScanKind.Unknown, first: true);
                var before = vm.Candidates;
                var detail = vm.EvidenceDetail;
                gate.Hold();
                vm.Filter = vm.Filters.Single(item => item.Kind == (first ? MemoryScanKind.Unknown : MemoryScanKind.Decreased));
                (first ? vm.FirstCmd : vm.NextCmd).Execute(null);
                Assert(vm.Busy && vm.CancelCmd.CanRun(null) && !vm.FirstCmd.CanRun(null) && !vm.NextCmd.CanRun(null),
                    "A running scan can only be cancelled.");
                change(vm);
                gate.Release();
                NclEvidenceDialogT.Pump(dispatcher, vm.Operation);
                Assert(!vm.Busy && vm.Status == UiText.GetText("Discovery.SelectionChanged"),
                    $"Changing the {name} during a scan discards it: {vm.Status}");
                Assert(keepsTrace ? ReferenceEquals(vm.Candidates, before) && vm.EvidenceDetail == detail : vm.Candidates.Length == 0 && vm.EvidenceDetail.Length == 0,
                    $"After the {name} changed the window shows only what still holds.");
                Assert(vm.FirstCmd.CanRun(null) && vm.NextCmd.CanRun(null) == (keepsTrace && vm.Filter.Kind != MemoryScanKind.Unknown),
                    "Commands follow the kept trace: " + name);

                // Recovery with the new choices.
                Scan(dispatcher, vm, MemoryScanKind.Unknown, first: true);
                Assert(vm.Candidates.Length > 0 && vm.Status.StartsWith("Scan ", StringComparison.Ordinal), "A new scan works: " + vm.Status);
            }
        }

        // Plain cancellation keeps the earlier result and says so.
        var held = new GatedSource();
        var cancelled = new CheatDiscoveryVm(held.Source);
        Scan(dispatcher, cancelled, MemoryScanKind.Unknown, first: true);
        var kept = cancelled.Candidates;
        held.Hold();
        cancelled.Filter = cancelled.Filters.Single(item => item.Kind == MemoryScanKind.Changed);
        cancelled.NextCmd.Execute(null);
        cancelled.CancelCmd.Execute(null);
        held.Release();
        NclEvidenceDialogT.Pump(dispatcher, cancelled.Operation);
        Assert(cancelled.Status == UiText.GetText("Discovery.Canceled") && ReferenceEquals(cancelled.Candidates, kept) &&
               cancelled.NextCmd.CanRun(null), "Cancelling keeps the earlier result.");
        Scan(dispatcher, cancelled, MemoryScanKind.Unchanged);
        Assert(cancelled.Candidates.Length > 0, "A refinement after a cancelled one still works.");
    }

    private static void Failures(Dispatcher dispatcher)
    {
        // Another boot between First and Next withdraws everything.
        var source = new GatedSource();
        var vm = new CheatDiscoveryVm(source.Source);
        Scan(dispatcher, vm, MemoryScanKind.Unknown, first: true);
        source.Reboot();
        Scan(dispatcher, vm, MemoryScanKind.Unchanged);
        Assert(vm.Status == UiText.GetText("Discovery.Error.SessionChanged") && vm.Candidates.Length == 0 && vm.Selected is null &&
               vm.SessionIdentity.Length == 0 && vm.ExportPreview.Length == 0 && !vm.NextCmd.CanRun(null),
            "Nothing of the old boot stays visible: " + vm.Status);
        Scan(dispatcher, vm, MemoryScanKind.Unknown, first: true);
        Assert(vm.Candidates.Length > 0, "The new boot can be scanned.");

        // A failed read and an unexpected exception keep the earlier result.
        var kept = vm.Candidates;
        source.Fault = new GuestSnapshotException(GuestSnapshotError.ProtocolFailed, "x");
        Scan(dispatcher, vm, MemoryScanKind.Unchanged);
        Assert(vm.Status == UiText.GetText("Discovery.Error.ProtocolFailed") && ReferenceEquals(vm.Candidates, kept), vm.Status);
        source.Fault = new InvalidDataException("boom");
        Scan(dispatcher, vm, MemoryScanKind.Unchanged);
        Assert(vm.Status == UiText.Fmt("Discovery.Failed", "boom") && ReferenceEquals(vm.Candidates, kept) && !vm.Busy, vm.Status);
        source.Fault = null;

        // Malformed operands cost no snapshot.
        var reads = source.Reads;
        foreach (var operand in new[] { "", "1E", "zz", "-1", "4294967296" })
        {
            vm.Operand = operand;
            Scan(dispatcher, vm, MemoryScanKind.Exact);
            Assert(vm.Status == UiText.GetText("Discovery.Invalid") && source.Reads == reads, "Operand '" + operand + "': " + vm.Status);
        }
    }

    private static void Closing(Dispatcher dispatcher)
    {
        var source = new GatedSource();
        var vm = new CheatDiscoveryVm(source.Source);
        source.Hold();
        vm.FirstCmd.Execute(null);
        vm.Close();
        source.Release();
        NclEvidenceDialogT.Pump(dispatcher, vm.Operation);
        Assert(vm.Candidates.Length == 0 && !vm.FirstCmd.CanRun(null) && !vm.NextCmd.CanRun(null) && !vm.CancelCmd.CanRun(null),
            "A closed window publishes nothing and starts nothing.");
    }

    // The same view model over the PINE helper session and the fake server.
    private static void ThroughBridge(Dispatcher dispatcher, string root)
    {
        // Started and stopped off this thread: its loop must not depend on the
        // dispatcher that waits for it.
        var server = Task.Run(() => new FakePineServer()).GetAwaiter().GetResult();
        try
        {
            var game = new SyntheticGame();
            game.Attach(server);
            var log = Path.Combine(root, "bridge.log");
            game.WriteBoot(log, "0:00:01.000000");
            var started = DateTime.UtcNow.AddMinutes(-1);
            var module = new GuestScanRange(SyntheticGame.ModuleStart, SyntheticGame.PageSize);
            var session = new GuestSnapshotSession(
                new PineSnapshotReader(server.Port, new PineLimits()),
                new GuestLogBootProbe(log, game.Key.Serial, game.Key.AppVersion, () => (4242, started)),
                new GuestSnapshotRequest(game.Key, [module, new GuestScanRange(game.Heap, SyntheticGame.PageSize)]),
                CheatProvenance.SyntheticFixture);
            var vm = new CheatDiscoveryVm(new DiscoverySource(session, module, "Fixture", "Offline")) { Operand = "30" };
            Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
            game.Shoot();
            Scan(dispatcher, vm, MemoryScanKind.Decreased);
            Scan(dispatcher, vm, MemoryScanKind.Unchanged);
            game.Shoot();
            Scan(dispatcher, vm, MemoryScanKind.Decreased);
            Assert(vm.Candidates.Single().Address == game.Ammo && vm.SessionIdentity.Contains(game.Key.Serial, StringComparison.Ordinal) &&
                   vm.SnapshotStatus.Contains(UiText.GetText("Discovery.Consistency.Running"), StringComparison.Ordinal),
                "The window isolates ammunition through the bridge: " + vm.Status);
            vm.PointerCmd.Execute(null);
            NclEvidenceDialogT.Pump(dispatcher, vm.Operation);
            Assert(vm.Pointers.Length > 0, "Pointers through the bridge: " + vm.Status);
            game.AppendBoot(log, "0:07:00.000000");
            Scan(dispatcher, vm, MemoryScanKind.Unchanged);
            Assert(vm.Status == UiText.GetText("Discovery.Error.SessionChanged") && vm.Candidates.Length == 0, "A same-game reboot ends the trace.");
        }
        finally
        {
            Task.Run(() => server.DisposeAsync().AsTask()).GetAwaiter().GetResult();
        }
    }

    // The window finds the running game by itself, waits for the user's consent
    // and never falls back to practice data. Nothing here opened or analyzed an
    // RPCS3 folder in the main window: the first field candidate needed that
    // analysis without saying so, and its First Scan stayed disabled.
    private static void LiveGame(Dispatcher dispatcher, string root)
    {
        var server = Task.Run(() => new FakePineServer()).GetAwaiter().GetResult();
        try
        {
            var game = new SyntheticGame();
            game.Attach(server);
            var folder = Path.Combine(root, "emulator");
            var log = Path.Combine(folder, "log", "RPCS3.log");
            var ipc = Path.Combine(folder, "config", "ipc.yml");
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            Directory.CreateDirectory(Path.GetDirectoryName(ipc)!);
            var emulator = new GuestEmulator(4242, DateTime.UtcNow.AddMinutes(-1), folder);
            var running = new List<GuestEmulator>();
            var listening = false;
            DiscoveryLive Live(string helper, CheatProvenance provenance) =>
                new(() => [.. running], port => listening && port == server.Port, helper, provenance);
            var helper = Path.Combine(AppContext.BaseDirectory, "R3PineHelper.exe");
            var vm = new CheatDiscoveryVm(Live(helper, CheatProvenance.SyntheticFixture));
            void Expect(GuestLiveState state)
            {
                NclEvidenceDialogT.Pump(dispatcher, vm.ObserveAsync());
                Assert(vm.SourceNote == UiText.GetText("Discovery.Live." + state) && !vm.Connected && !vm.FirstCmd.CanRun(null) &&
                       vm.ConnectCmd.CanRun(null) == (state == GuestLiveState.Ready), $"Expected {state}: {vm.SourceNote}");
            }

            Assert(!vm.FirstCmd.CanRun(null) && vm.SessionIdentity.Length == 0 && vm.SourceTitle != UiText.GetText("Discovery.Fixture"),
                "Nothing synthetic stands in for the game.");
            Expect(GuestLiveState.NoEmulator);
            running.AddRange([emulator, emulator with { ProcessId = 4243 }]);
            Expect(GuestLiveState.SeveralEmulators);
            running.RemoveAt(1);
            Expect(GuestLiveState.NoLog);
            File.WriteAllText(log, "0:00:00.000000 RPCS3 v0.0.0-fake synthetic log\n");
            Expect(GuestLiveState.NoGame);
            game.WriteBoot(log, "0:00:01.000000");
            Expect(GuestLiveState.NoDataRange);
            WriteLiveBoot(game, log, "0:00:01.000000");
            Expect(GuestLiveState.IpcDisabled);
            File.WriteAllText(ipc, $"IPC Server enabled: false\nIPC Port: {server.Port}\n");
            Expect(GuestLiveState.IpcDisabled);
            File.WriteAllText(ipc, $"IPC Server enabled: true\nIPC Port: {server.Port}\n");
            Expect(GuestLiveState.IpcSilent);
            listening = true;
            Expect(GuestLiveState.Ready);
            Assert(vm.SourceTitle == "Synthetic Title" && vm.SessionIdentity.Contains(game.Key.Serial, StringComparison.Ordinal) &&
                   vm.SessionIdentity.Contains(game.Key.PpuHash, StringComparison.Ordinal), "The running game is named before anything is read.");

            vm.ConnectCmd.Execute(null);
            Assert(vm.Connected && vm.FirstCmd.CanRun(null) && !vm.ConnectCmd.CanRun(null), "Consent opens the session: " + vm.Status);
            NclEvidenceDialogT.Pump(dispatcher, vm.ObserveAsync());
            Assert(vm.Coverage == UiText.Fmt("Discovery.Coverage.Available", "0.01 MiB") &&
                   vm.Excluded.Contains(UiText.GetText("Discovery.Excluded.Dynamic"), StringComparison.Ordinal),
                "A log without allocations offers the static data alone and says so: " + vm.Coverage + " " + vm.Excluded);
            vm.Operand = "30";
            Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
            Assert(vm.Candidates.Length == 3, "The value is found with its decoys: " + vm.Status + " " + vm.ErrorDetail);
            game.Shoot();
            vm.Operand = "29";
            Scan(dispatcher, vm, MemoryScanKind.Exact);
            Assert(vm.Candidates.Single().Address == game.Ammo, "Typing the new number isolates it: " + vm.Status);
            NclEvidenceDialogT.Pump(dispatcher, vm.ObserveAsync());
            Assert(vm.Connected && vm.HasTrace, "The same boot keeps its results.");

            // The same game restarted: noticed without a scan.
            File.AppendAllText(log, LiveBoot(game, "0:09:00.000000"));
            NclEvidenceDialogT.Pump(dispatcher, vm.ObserveAsync());
            Assert(!vm.Connected && !vm.HasTrace && vm.Candidates.Length == 0 && vm.ConnectCmd.CanRun(null) &&
                   vm.Status == UiText.GetText("Discovery.Live.Ended"), "A restart ends the session: " + vm.Status);

            // The same boot under a restarted emulator is another session, and a
            // log older than the emulator names no running game.
            vm.ConnectCmd.Execute(null);
            Assert(vm.Connected, "The new boot can be read.");
            running[0] = emulator with { ProcessId = 4300 };
            NclEvidenceDialogT.Pump(dispatcher, vm.ObserveAsync());
            Assert(!vm.Connected && vm.Status == UiText.GetText("Discovery.Live.Ended"), "An emulator restart ends the session.");
            running[0] = emulator with { StartedUtc = DateTime.UtcNow.AddHours(1) };
            Expect(GuestLiveState.NoGame);

            // A replaced log is read from its start: another game, another version.
            running[0] = emulator;
            WriteLiveBoot(game, log, "0:00:05.000000");
            var other = File.ReadAllText(log).Replace(game.Key.Serial, "BCES00509", StringComparison.Ordinal)
                .Replace("APP_VER=" + game.Key.AppVersion, "APP_VER=01.07", StringComparison.Ordinal);
            File.WriteAllText(log, other);
            Expect(GuestLiveState.Ready);
            Assert(vm.SessionIdentity.StartsWith("BCES00509 | 01.07 | ", StringComparison.Ordinal), "The log names the running game: " + vm.SessionIdentity);

            // The log names that game but the server runs another: refused.
            vm.ConnectCmd.Execute(null);
            Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
            Assert(vm.Status == UiText.GetText("Discovery.Error.IdentityMismatch") && vm.Candidates.Length == 0, "Another game is refused: " + vm.Status);
            File.AppendAllText(log, "0:10:00.000000 SYS: Stopping emulator...\n");
            Expect(GuestLiveState.NoGame);

            WriteLiveBoot(game, log, "0:00:07.000000");
            Expect(GuestLiveState.Ready);
            vm.ConnectCmd.Execute(null);
            running.Clear();
            Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
            Assert(vm.Status == UiText.GetText("Discovery.Error.NoRunningBoot") && vm.ErrorDetail.StartsWith("NoRunningBoot", StringComparison.Ordinal),
                "A closed emulator is never read: " + vm.Status);
            Expect(GuestLiveState.NoEmulator);

            // A real session never records a test server.
            running.Add(emulator);
            vm = new CheatDiscoveryVm(Live(helper, CheatProvenance.Field)) { Operand = "30" };
            Expect(GuestLiveState.Ready);
            vm.ConnectCmd.Execute(null);
            Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
            Assert(vm.Candidates.Length == 0 && vm.ErrorDetail.Length > 0, "The test server is refused: " + vm.Status);

            vm = new CheatDiscoveryVm(Live(Path.Combine(root, "missing.exe"), CheatProvenance.Field));
            Expect(GuestLiveState.Ready);
            vm.ConnectCmd.Execute(null);
            Assert(!vm.Connected && vm.Status == UiText.GetText("Discovery.Live.NoHelper"), "A missing helper is named.");
        }
        finally
        {
            Task.Run(() => server.DisposeAsync().AsTask()).GetAwaiter().GetResult();
        }
    }

    // A value in memory the game allocated, through the helper: what is offered,
    // what was covered, and what a partial search that found nothing says.
    private static void DynamicMemory(Dispatcher dispatcher, string root)
    {
        var server = Task.Run(() => new FakePineServer()).GetAwaiter().GetResult();
        try
        {
            const uint Objects = 0x3100_0000;
            const uint Picture = 0x3200_0000;
            var game = new SyntheticGame();
            game.Attach(server);
            var objects = new byte[0x2_0000];
            objects[0x1_0007] = 77;
            server.Map(Objects, objects);
            server.Map(Picture, new byte[0x10_0000]);
            var folder = Path.Combine(root, "dynamic");
            var log = Path.Combine(folder, "log", "RPCS3.log");
            var ipc = Path.Combine(folder, "config", "ipc.yml");
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            Directory.CreateDirectory(Path.GetDirectoryName(ipc)!);
            File.WriteAllText(ipc, $"IPC Server enabled: true\nIPC Port: {server.Port}\n");
            WriteLiveBoot(game, log, "0:00:01.000000");
            void Call(string channel, string text) => File.AppendAllText(
                log, $"\u00b7W 0:00:02.000000 {{PPU[0x1000000] Thread (main_thread) [0x000abc]}} {channel}: {text}\n");
            Call("sys_memory", "sys_memory_allocate(): Allocated 0x31000000 address (size=0x20000)");
            Call("sys_memory", "sys_memory_allocate(): Allocated 0x32000000 address (size=0x100000)");
            Call("sys_rsx", "sys_rsx_context_iomap(context_id=0x55555555, io=0x0, ea=0x32000000, size=0x100000, flags=0x0)");

            var emulator = new GuestEmulator(4242, DateTime.UtcNow.AddMinutes(-1), folder);
            var vm = new CheatDiscoveryVm(new DiscoveryLive(
                () => [emulator], port => port == server.Port, Path.Combine(AppContext.BaseDirectory, "R3PineHelper.exe"), CheatProvenance.SyntheticFixture));
            NclEvidenceDialogT.Pump(dispatcher, vm.ObserveAsync());
            Assert(vm.Coverage.Length == 0 && vm.Excluded.Length == 0, "Nothing is said about memory before consent.");
            vm.ConnectCmd.Execute(null);
            NclEvidenceDialogT.Pump(dispatcher, vm.ObserveAsync());
            Assert(vm.Coverage == UiText.Fmt("Discovery.Coverage.Available", "0.13 MiB") &&
                   vm.Excluded.Contains(UiText.Fmt("Discovery.Excluded.Graphics", "1 MiB"), StringComparison.Ordinal) &&
                   !vm.Excluded.Contains(UiText.GetText("Discovery.Excluded.Dynamic"), StringComparison.Ordinal),
                "Allocated memory is offered without the graphics part: " + vm.Coverage + " " + vm.Excluded);

            var progress = new List<(double Percent, string Text)>();
            vm.PropChg += (_, change) =>
            {
                if (change.PropertyName == nameof(vm.ProgressText) && vm.ProgressKnown)
                {
                    progress.Add((vm.ProgressPercent, vm.ProgressText));
                }
            };
            vm.Operand = "77";
            Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
            Assert(vm.Candidates.Single().Address == Objects + 0x1_0004, "The value in allocated memory is found: " + vm.Status + " " + vm.ErrorDetail);
            // One address left: the analysis follows by itself with its own progress.
            Assert(progress.Count >= 1 && progress[0].Percent == 100 && progress[0].Text == UiText.Fmt("Discovery.Progress", "0.13 MiB", "0.13 MiB") &&
                   vm.ProgressText.Length == 0 && !vm.ProgressKnown && vm.AnalysisStatus.Length > 0,
                "Progress ends at its total and is then cleared: " + progress.Count + " " + vm.AnalysisStatus);
            Assert(vm.Coverage == UiText.Fmt("Discovery.Coverage.Known", "0.13 MiB", "1.13 MiB", 11), "The share of the known memory: " + vm.Coverage);
            Assert(vm.Status.Contains(" · ", StringComparison.Ordinal) && vm.Status.EndsWith(" s", StringComparison.Ordinal), "The time is shown: " + vm.Status);

            // Freed and allocated again: the address is not followed, and the
            // text says that a part was left out.
            Call("sys_memory", "sys_memory_free(addr=0x31000000)");
            Call("sys_memory", "sys_memory_allocate(): Allocated 0x31000000 address (size=0x20000)");
            Scan(dispatcher, vm, MemoryScanKind.Exact);
            Assert(vm.Candidates.Length == 0 && vm.Guide == UiText.GetText("Discovery.Guide.None") &&
                   vm.Excluded.Contains(UiText.Fmt("Discovery.Excluded.Changed", "0.13 MiB"), StringComparison.Ordinal),
                "A reused address is dropped and explained: " + vm.Excluded);
            vm.NewCmd.Execute(null);
            Assert(vm.Coverage.Length > 0, "A new scan shows what is available again.");
        }
        finally
        {
            Task.Run(() => server.DisposeAsync().AsTask()).GetAwaiter().GetResult();
        }
    }

    internal static void WriteLiveBoot(SyntheticGame game, string log, string time) =>
        File.WriteAllText(log, "0:00:00.000000 RPCS3 v0.0.0-fake synthetic log\n" + LiveBoot(game, time));

    // The game's writable segments, then a system module loaded after its hash.
    private static string LiveBoot(SyntheticGame game, string time)
    {
        static string Segment(string time, uint start, string flags) =>
            $"{time} ppu_loader: ** Segment: p_type=0x1, p_vaddr=0x{start:x}, p_filesz=0x10, p_memsz=0x1000, flags={flags}\n";
        return time + " SYS: Title: Synthetic Title\n" + time + " SYS: Serial: " + game.Key.Serial + "\n" +
               time + " SYS: Version: APP_VER=" + game.Key.AppVersion + " VERSION=09.99\n" +
               Segment(time, SyntheticGame.CodeStart, "0x400005") + Segment(time, SyntheticGame.ModuleStart, "0x600006") +
               Segment(time, 0, "0x600006") + Segment(time, game.Heap, "0x600006") +
               time + " ppu_loader: PPU executable hash: PPU-" + game.Key.PpuHash + " (<- 15)\n" + Segment(time, 0x4000_0000, "0x600006");
    }

    private static void Strings()
    {
        foreach (var language in new[] { UiText.EnLang, UiText.ArabLang })
        {
            UiText.SetLang(language);
            foreach (var key in Enum.GetValues<GuestSnapshotError>().Select(error => "Discovery.Error." + error)
                         .Concat(Enum.GetValues<SnapshotConsistency>().Select(value => "Discovery.Consistency." + value))
                         .Concat(Enum.GetValues<ValueDiscoveryConfidence>().Select(value => "Discovery.Confidence." + value))
                         .Concat(Enum.GetValues<MemoryScanKind>().Select(value => "Discovery.Filter." + value))
                         .Concat(Enum.GetValues<MemoryValueType>().Select(value => "Discovery.Type." + value))
                         .Concat(Enum.GetValues<MemoryScanLimit>().Select(value => "Discovery.Limit." + value))
                         .Concat(Enum.GetValues<GuestExclusion>().Where(value => value != GuestExclusion.None).Select(value => "Discovery.Excluded." + value))
                         .Concat(Enum.GetValues<GuestLiveState>().Select(value => "Discovery.Live." + value))
                         .Concat(Enum.GetValues<DiscoveryGameState>().Where(value => value != DiscoveryGameState.None).Select(value => "Discovery.Game." + value))
                         .Concat(Enum.GetValues<DiscoveryGoal>().SelectMany(value => new[] { "Discovery.Goal." + value, $"Discovery.Goal.{value}.Hint" }))
                         .Concat(Enum.GetValues<PpuCandidateReason>().Select(value => "Discovery.Reason." + value))
                         .Concat(Enum.GetValues<PpuDraftRefusal>().Select(value => "Discovery.Draft.Refused." + value))
                         .Concat(Enum.GetNames<PpuWriterRefusal>().Select(name => "Discovery.Verify.Refused." + name))
            .Concat(Enum.GetValues<PpuCheatKind>().Where(kind => kind is not (PpuCheatKind.Unknown or PpuCheatKind.ValueModification)).Select(kind => "Discovery.Verify.Kind." + kind))
            .Concat(Enum.GetNames<WriterWatchError>().Select(name => "Discovery.Verify.Error." + name))
            .Concat(["Discovery.ForWatch", "Discovery.Verify", "Discovery.VerifyWriter", "Discovery.Verify.Ready", "Discovery.Verify.NeedsBoot",
                "Discovery.Verify.Play", "Discovery.Verify.Progress", "Discovery.Verify.Confirmed", "Discovery.Verify.Coverage",
                "Discovery.Draft.NotConfirmed", "Discovery.Draft.WriterConfirmed"])
            .Concat(["Discovery.Analysis", "Discovery.Analyze", "Discovery.Instructions", "Discovery.Draft", "Discovery.Analysis.NoPointer",
                             "Discovery.Analysis.NoRoot", "Discovery.PointerResults.More", "Discovery.PointerResults.Shown", "Discovery.PointerResults.None", "Discovery.Live.Resumed", "Discovery.Live.TooLarge",
                             "Discovery.Chains.Damaged", "Discovery.Chains.Unread", "Discovery.Chains.Unsaved",
                             "Discovery.Analysis.Places", "Discovery.Analysis.Static", "Discovery.Analysis.OneBoot", "Discovery.Analysis.Confirmed", "Discovery.Analysis.Leading",
                             "Discovery.Analysis.Unknown", "Discovery.Analysis.NoStore", "Discovery.Analysis.Patched", "Discovery.Draft.Unverified",
                             "Discovery.Draft.MayBeShared", "Discovery.Draft.None", "Discovery.Reason.Separator"])
                         .Concat(["Discovery.Goal", "Discovery.Game", "Discovery.Launch", "Discovery.Game.Failed", "Discovery.Live.Looking", "Discovery.Live.Ended", "Discovery.Live.NoHelper",
                             "Discovery.Coverage", "Discovery.Coverage.Available", "Discovery.Coverage.Known", "Discovery.Coverage.Unknown",
                             "Discovery.Excluded", "Discovery.Excluded.Dynamic", "Discovery.Excluded.Always", "Discovery.Settling", "Discovery.Progress",
                             "Discovery.Consistency.Batches", "Discovery.Snapshot", "Discovery.NoSnapshot", "Discovery.Advanced", "Discovery.Results",
                             "Discovery.Guide.Connect", "Discovery.Guide.First", "Discovery.Guide.Next", "Discovery.Guide.Few", "Discovery.Guide.None"]))
            {
                var text = UiText.GetText(key);
                Assert(text.Length > 0 && !text.Contains("Discovery.", StringComparison.Ordinal) &&
                       (language == UiText.EnLang) == !text.Any(ch => ch >= '\u0600' && ch <= '\u06FF'),
                    $"Missing {language} text for {key}: {text}");
            }
        }
    }

    // A goal chooses the starting search and withdraws what was found for
    // another one. It never takes the choice away from the user.
    private static void Goals(Dispatcher dispatcher)
    {
        var vm = new CheatDiscoveryVm();
        Assert(vm.Goal.Goal == DiscoveryGoal.Number && vm.Goals.Length == Enum.GetValues<DiscoveryGoal>().Length, "Any number is the start.");
        foreach (var choice in vm.Goals.Skip(1).Append(vm.Goals[0]))
        {
            vm.Goal = choice;
            var bar = choice.Goal is DiscoveryGoal.Health or DiscoveryGoal.Ability;
            Assert(vm.ValueType.Type == (bar ? MemoryValueType.SinglePrecision : MemoryValueType.Unsigned32) &&
                   vm.Filter.Kind == (bar ? MemoryScanKind.Unknown : MemoryScanKind.Exact) && vm.NeedsOperand == !bar &&
                   vm.GoalHint == UiText.GetText($"Discovery.Goal.{choice.Goal}.Hint"), $"{choice.Goal} starts as {vm.ValueType.Type}, {vm.Filter.Kind}.");
        }

        vm.Goal = vm.Goals.Single(item => item.Goal == DiscoveryGoal.Money);
        vm.Operand = "30";
        Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
        Assert(vm.HasTrace && vm.Candidates.Length > 0, "The money is found: " + vm.Status);
        vm.Goal = vm.Goals.Single(item => item.Goal == DiscoveryGoal.Ammo);
        Assert(!vm.HasTrace && vm.Candidates.Length == 0 && vm.Filter.Kind == MemoryScanKind.Exact && vm.Operand == "30" &&
               vm.Status == UiText.GetText("Discovery.Ready"), "Another goal starts over: " + vm.Status);

        vm.Goal = vm.Goals.Single(item => item.Goal == DiscoveryGoal.Health);
        vm.ValueType = vm.ValueTypes.Single(item => item.Type == MemoryValueType.Unsigned32);
        Scan(dispatcher, vm, MemoryScanKind.Unknown, first: true);
        Assert(vm.Goal.Goal == DiscoveryGoal.Health && vm.HasTrace && vm.Filter.Kind == MemoryScanKind.Changed,
            "Another type under the same goal is the user's choice: " + vm.Status);

        vm.FirstCmd.Execute(null);
        vm.Goal = vm.Goals.Single(item => item.Goal == DiscoveryGoal.Points);
        NclEvidenceDialogT.Pump(dispatcher, vm.Operation);
        Assert(!vm.HasTrace && vm.Candidates.Length == 0, "A goal chosen during a scan discards its result: " + vm.Status);
    }

    internal static void Scan(Dispatcher dispatcher, CheatDiscoveryVm vm, MemoryScanKind kind, bool first = false)
    {
        vm.Filter = vm.Filters.Single(item => item.Kind == kind);
        var command = first ? vm.FirstCmd : vm.NextCmd;
        Assert(command.CanRun(null), $"{(first ? "First" : "Next")} {kind} must be available: {vm.Status}");
        command.Execute(null);
        NclEvidenceDialogT.Pump(dispatcher, vm.Operation);
    }

    private static void OnDispatcher(Action<Dispatcher> test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                test(dispatcher);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(60)))
        {
            throw new TimeoutException("The discovery view-model checks did not finish within sixty seconds.");
        }

        if (failure is not null)
        {
            throw new InvalidOperationException(failure.Message, failure);
        }
    }

    private static void Assert(bool condition, string message) => TestAssert.Assert(condition, message);

    // The offline practice game, held at the read and rebooted on request.
    private sealed class GatedSource : IGuestSnapshotReader, IGuestBootProbe
    {
        private readonly DiscoveryFixture _game = new();
        private TaskCompletionSource _gate = Opened();
        private long _boot;

        public GatedSource()
        {
            var request = DiscoveryFixture.Create().Session!.Request;
            Source = new DiscoverySource(
                new GuestSnapshotSession(this, this, request, CheatProvenance.SyntheticFixture), request.Ranges[0], "Fixture", "Offline");
        }

        public DiscoverySource Source { get; }

        public int Reads { get; private set; }

        public Exception? Fault { get; set; }

        public void Hold() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _gate.TrySetResult();

        public void Reboot() => _boot++;

        public async Task<GuestBootObservation?> ObserveAsync(CancellationToken cancellationToken) =>
            await _game.ObserveAsync(cancellationToken) is { } seen
                ? seen with { Boot = seen.Boot with { BootOffset = _boot } }
                : null;

        // Finishes its read even when cancelled meanwhile: the late result is
        // exactly what must not be shown.
        public async Task<GuestSnapshotData> ReadAsync(GuestSnapshotRequest request, bool synthetic, CancellationToken cancellationToken)
        {
            Reads++;
            await _gate.Task;
            return Fault is null ? await _game.ReadAsync(request, synthetic, CancellationToken.None) : throw Fault;
        }

        private static TaskCompletionSource Opened()
        {
            var opened = new TaskCompletionSource();
            opened.SetResult();
            return opened;
        }
    }
}
