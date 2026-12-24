using System.Diagnostics;
using System.Globalization;
using R3Config.Lang;
using R3Config.Svc.Discovery;

namespace R3Config.Vm;

// Sweeps the memory of one DiscoverySource. Every result belongs to the choices
// and the boot it was started with: changing a choice while a scan runs
// cancels it, and a changed boot withdraws everything found in the old one.
internal sealed partial class CheatDiscoveryVm : VmBase
{
    // The text of a choice or a row is also what a screen reader says for it.
    public sealed record FilterChoice(MemoryScanKind Kind, string Label)
    {
        public override string ToString() => Label;
    }

    public sealed record ValueChoice(MemoryValueType Type, string Label)
    {
        public override string ToString() => Label;
    }

    public sealed record CandidateRow(uint Address, string Display)
    {
        public override string ToString() => Display;
    }

    public sealed record PointerRow(GuestPointerChain Chain, string Display)
    {
        public override string ToString() => Display;
    }

    private const int DisplayLimit = 200;
    private const int PatternWidth = 4;
    private const int FewCandidates = 10;
    private const int PointerDepth = 5;

    // A game object rarely exceeds 4 KiB. The wider window, the reach of one
    // PowerPC store, is tried only when the first gives no chain.
    private static readonly PointerWindow[] PointerWindows = [new(0, 0x1000), new(0, 0x7FFF)];
    private readonly DiscoveryLive? _live;
    private readonly DiscoveryKeep _keep = new();
    private DiscoverySource _source;
    private GuestLiveObservation? _seen;
    private GuestLiveGame? _connected;
    private bool _observing;
    private CancellationTokenSource? _cancel;
    private ValueDiscovery? _trace;
    private GuestSweepStep? _step;
    private int _steps;
    private GuestMemoryMap? _map;
    private GuestSweepProgress? _progress;
    private CandidateRow? _selected;
    private PointerRow? _pointer;
    private ValueChoice _valueType;
    private FilterChoice _filter;
    private string _operand = string.Empty;
    private string _upper = string.Empty;
    private string _status;
    private string _error = string.Empty;
    private bool _hex;
    private int _selection;
    private bool _closed;

    // The running game. Until the user agrees there is nothing to scan, and no
    // practice data ever takes its place.
    public CheatDiscoveryVm(DiscoveryLive live, IDiscoveryLaunchHost? host = null)
        : this(DiscoveryLive.Waiting)
    {
        _live = live;
        _keep = live.Keep;
        _host = host;
        _filter = Filters.Single(item => item.Kind == MemoryScanKind.Exact);
    }

    public CheatDiscoveryVm(DiscoverySource? source = null)
    {
        _source = source ?? DiscoveryFixture.Create();
        _status = Get(_source.Session is null ? "FieldSetup" : "Ready");
        ValueTypes = Enum.GetValues<MemoryValueType>()
            .Select(type => new ValueChoice(type, Get($"Type.{type}"))).ToArray();
        _valueType = ValueTypes.Single(item => item.Type == MemoryValueType.Unsigned32);
        Filters = Enum.GetValues<MemoryScanKind>()
            .Select(kind => new FilterChoice(kind, Get($"Filter.{kind}"))).ToArray();
        _filter = Filters[0];
        FirstCmd = new AsyncCmd(() => Operation = ScanThenAnalyzeAsync(true), CanStart);
        NextCmd = new AsyncCmd(() => Operation = ScanThenAnalyzeAsync(false), CanRefine);
        CreateAnalysis();
        CreateVerify();
        PointerCmd = new AsyncCmd(() => Operation = FindPointersAsync(), () => CanStart() && _step is not null && Selected is not null);
        NewCmd = new RelayCmd(StartOver, () => CanStart() && HasTrace);
        ConnectCmd = new RelayCmd(Connect, CanConnect);
        LaunchCmd = new RelayCmd(Launch, CanLaunch);
        CancelCmd = new RelayCmd(() => _cancel?.Cancel(), () => Busy);
    }

    public ValueChoice[] ValueTypes { get; }
    public FilterChoice[] Filters { get; }
    public AsyncCmd FirstCmd { get; }
    public AsyncCmd NextCmd { get; }
    public AsyncCmd PointerCmd { get; }
    public RelayCmd NewCmd { get; }
    public RelayCmd ConnectCmd { get; }
    public RelayCmd CancelCmd { get; }
    public string SourceTitle => _seen?.Game?.Title ?? Get(_source.TitleKey);
    public string SourceNote => _live is null || _source.Session is not null
        ? Get(_source.NoteKey)
        : Get("Live." + (
            _seen is not { } seen ? "Looking"
            : _started is not null && seen.Game is null ? nameof(GuestLiveState.GameStarting)
            : seen.State.ToString()));
    public bool Connected => _source.Session is not null;
    public bool HasTrace => _trace is not null;
    public bool NeedsOperand => TakesValue(Filter.Kind);
    public bool NeedsUpper => Filter.Kind == MemoryScanKind.Between;

    // What the current stage and value type accept.
    public FilterChoice[] StageFilters => [.. Filters.Where(item => Accepts(item.Kind))];

    // The next thing to do, from what is known now.
    public string Guide => Get("Guide." + (
        !Connected ? "Connect"
        : _trace is null ? "First"
        : _trace.Result.Count == 0 ? "None"
        : _trace.Result.Count > FewCandidates ? "Next"
        : "Few"));

    // The engine's own words for the last failure, to copy into a report.
    public string ErrorDetail { get => _error; private set => Set(ref _error, value); }
    public bool Busy => _cancel is not null;
    public string Status { get => _status; private set => Set(ref _status, value); }
    public CandidateRow[] Candidates { get; private set; } = [];
    public PointerRow[] Pointers { get; private set; } = [];

    // The last started operation, for tests and for awaiting its end.
    internal Task Operation { get; private set; } = Task.CompletedTask;

    public string Operand
    {
        get => _operand;
        set
        {
            if (Set(ref _operand, value ?? string.Empty))
            {
                SelectionChanged();
            }
        }
    }

    public string Upper
    {
        get => _upper;
        set
        {
            if (Set(ref _upper, value ?? string.Empty))
            {
                SelectionChanged();
            }
        }
    }

    // Advanced: operands as the guest's own bytes instead of a number.
    public bool HexInput
    {
        get => _hex;
        set
        {
            if (Set(ref _hex, value))
            {
                SelectionChanged();
            }
        }
    }

    // Candidates of another type mean nothing under the new one.
    public ValueChoice ValueType
    {
        get => _valueType;
        set
        {
            if (value is not null && Set(ref _valueType, value))
            {
                SelectionChanged();
                Reset();
                if (!Busy && _source.Session is not null)
                {
                    Status = Get("Ready");
                }
            }
        }
    }

    public FilterChoice Filter
    {
        get => _filter;
        set
        {
            if (value is not null && Set(ref _filter, value))
            {
                OnChange(nameof(NeedsOperand));
                OnChange(nameof(NeedsUpper));
                SelectionChanged();
            }
        }
    }

    public CandidateRow? Selected
    {
        get => _selected;
        set
        {
            if (Set(ref _selected, value))
            {
                ShowPointers([]);
                ClearAnalysis();
                PointerCmd.RaiseCan();
                AnalyzeCmd.RaiseCan();
                VerifyCmd.RaiseCan();
                OnChange(nameof(ExportPreview));
            }
        }
    }

    public PointerRow? SelectedPointer
    {
        get => _pointer;
        set
        {
            if (Set(ref _pointer, value))
            {
                OnChange(nameof(ExportPreview));
            }
        }
    }

    public string SessionIdentity => _step is { } step
        ? string.Create(
            CultureInfo.InvariantCulture,
            $"{step.Game.Serial} | {step.Game.AppVersion} | PPU-{step.Game.PpuHash} | boot {step.Session[..16]} | generation {step.Mark.Generation} | {step.Provenance}")
        : _seen?.Game is { } game ? $"{game.Key.Serial} | {game.Key.AppVersion} | PPU-{game.Key.PpuHash}"
        : string.Empty;

    // How the last scan was read. Several batches are never one moment.
    public string SnapshotStatus => _step is { } step
        ? UiText.Fmt(
            "Discovery.Snapshot",
            step.Batches,
            Get("Consistency." + (step.Batches > 1 ? "Batches" : step.Paused ? "Paused" : "Running")))
        : Get("NoSnapshot");

    // What can be searched before the first scan, what was searched after it.
    public string Coverage => _step?.Coverage is { } coverage
        ? coverage.Percent is { } percent
            ? UiText.Fmt("Discovery.Coverage.Known", Size(coverage.ScannedBytes), Size(coverage.KnownBytes), percent)
            : UiText.Fmt("Discovery.Coverage.Unknown", Size(coverage.ScannedBytes))
        : _map is { } map ? UiText.Fmt("Discovery.Coverage.Available", Size(map.ProposedBytes))
        : string.Empty;

    // Why the rest was left out. Stacks and system modules are never named by
    // the log, so they are always in this list.
    public string Excluded
    {
        get
        {
            if (_step is null && _map is null)
            {
                return string.Empty;
            }

            var regions = _step?.Coverage.Regions ?? _map!.Regions;
            var parts = Enum.GetValues<GuestExclusion>()
                .Where(reason => reason != GuestExclusion.None)
                .Select(reason => (Reason: reason, Bytes: regions.Where(region => region.Reason == reason).Sum(region => (long)region.Range.Length)))
                .Where(part => part.Bytes > 0)
                .Select(part => UiText.Fmt("Discovery.Excluded." + part.Reason, Size(part.Bytes)))
                .ToList();
            if ((_step?.Coverage.Map ?? _map!.State) == GuestMapState.StaticOnly)
            {
                parts.Add(Get("Excluded.Dynamic"));
            }

            parts.Add(Get("Excluded.Always"));
            return UiText.Fmt("Discovery.Excluded", string.Join(Get("Excluded.Separator"), parts));
        }
    }

    // Measured: bytes that are done out of the bytes the scan has to read.
    public bool ProgressKnown => _watching is { Planned: > 0 } || _progress is { Phase: GuestSweepPhase.Reading, Total: > 0 };
    public double ProgressPercent => _watching is { Planned: > 0 } watch ? Math.Min(100, watch.Seconds * 100 / watch.Planned)
        : _progress is { Total: > 0 } progress ? progress.Read * 100d / progress.Total : 0;
    public string ProgressText => _watching is { } watch ? WatchProgressText(watch) : _progress switch
    {
        null => string.Empty,
        { Phase: GuestSweepPhase.Settling } => Get("Settling"),
        var progress => UiText.Fmt("Discovery.Progress", Size(progress.Read), Size(progress.Total))
    };

    public string EvidenceDetail => _trace?.Assessment is { } assessment
        ? UiText.Fmt(
            "Discovery.Detail",
            Get($"Confidence.{assessment.Confidence}"),
            assessment.ControlledChanges,
            assessment.UnchangedControls,
            assessment.UnreadCandidates)
        : string.Empty;

    // Evidence only. A located value or a pointer chain is never a cheat, so
    // the record names its status and carries no NCL or YAML.
    public string ExportPreview
    {
        get
        {
            if (_step is not { } step || Selected is not { } row)
            {
                return string.Empty;
            }

            var game = step.Game;
            return CheatExport.Preview(new CheatDraft(
                Get("Title"),
                step.Title,
                SelectedPointer is null ? CheatOperation.ValueCandidate : CheatOperation.PointerChain,
                new CheatGameIdentity(game.Serial, game.AppVersion, game.PpuHash, step.CodeSha256 ?? string.Empty),
                row.Address,
                default,
                Provenance: step.Provenance)).Evidence;
        }
    }

    // The next window can go on with the search while the same boot runs.
    public void Close()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        _cancel?.Cancel();
        if (_connected is { } game)
        {
            KeepSearch(game);
        }

        // The helper removes its breakpoints and the game runs on.
        EndWatch();
    }

    private void KeepSearch(GuestLiveGame game)
    {
        if (_step is { } step && _trace is { } trace)
        {
            _keep.KeepSearch(new DiscoverySearch(
                _source, game, new DiscoveryResult(Goal.Goal, trace, step, _steps, _sawDown, _sawUp, Selected?.Address), Operation));
        }
        else
        {
            _keep.DropSearch();
        }
    }

    // Called on a timer while the window is open. A changed boot ends the
    // session at once, not only when the next scan notices it.
    public async Task ObserveAsync()
    {
        if (_live is not { } live || _closed || _observing || Busy)
        {
            return;
        }

        _observing = true;
        try
        {
            var (seen, ipcOff) = await Task.Run(() => (live.Observe(), ReadIpcOff()));
            if (_closed || Busy)
            {
                return;
            }

            _seen = seen;
            _ipcOff = ipcOff;
            FollowStart(seen);
            if (_keep.Search is { } kept && (seen.State == GuestLiveState.NoEmulator || (seen.Game is { } running && !kept.IsOf(running))))
            {
                _keep.DropSearch();
            }

            if (_connected is { } game && (seen.Game?.Key != game.Key || seen.Game.Boot != game.Boot))
            {
                _connected = null;
                EndWatch();
                _source = DiscoveryLive.Waiting;
                _map = null;
                ForgetCode();
                Reset();
                Status = Get("Live.Ended");
            }

            ShowSource();
            await ObserveMapAsync();
        }
        finally
        {
            _observing = false;
        }
    }

    // What could be searched right now. This reads the log, never the memory.
    private async Task ObserveMapAsync()
    {
        if (_source.Sweep is not { } sweep || _step is not null)
        {
            return;
        }

        GuestMemoryMap? map = null;
        try
        {
            map = await sweep.MapAsync(CancellationToken.None);
        }
        catch (GuestSnapshotException)
        {
            // The log is busy or gone; the next observation says which.
        }

        if (!_closed && ReferenceEquals(sweep, _source.Sweep))
        {
            _map = map?.State == GuestMapState.Ended ? null : map;
            ShowCoverage();
        }
    }

    private bool CanConnect() =>
        _live is not null && !Busy && !_closed && !Connected && _seen is { State: GuestLiveState.Ready, Game: not null } &&
        GameState != DiscoveryGameState.Mismatch && _keep.Search is not { Ended.IsCompleted: false };

    private void Connect()
    {
        if (!CanConnect() || _seen is not { Game: { } game } seen)
        {
            return;
        }

        if (_live!.Connect(game, seen.Port) is not { } source)
        {
            Status = Get("Live.NoHelper");
            return;
        }

        var kept = _keep.Search is { } search && search.IsOf(game) ? search : null;
        _keep.DropSearch();

        // The kept results are current only in the session that read them.
        _source = kept?.Result is null ? source : kept.Source;
        _connected = game;
        ConnectWatch(game.Boot);
        Status = Get(kept is null ? "Ready" : "Live.TooLarge");
        if (kept?.Result is { } result)
        {
            Restore(result);
        }

        ShowSource();
    }

    private void Restore(DiscoveryResult result)
    {
        _goal = Goals.Single(item => item.Goal == result.Goal);
        _valueType = ValueTypes.Single(item => item.Type == result.Trace.Result.Format.Type);
        OnChange(nameof(Goal));
        OnChange(nameof(GoalHint));
        OnChange(nameof(ValueType));
        (_trace, _step, _steps, _sawDown, _sawUp) = (result.Trace, result.Step, result.Steps, result.SawDown, result.SawUp);
        _lastExact = null;
        ShowCandidates(result.Trace.Result, result.Selected);
        Status = UiText.Fmt("Discovery.Live.Resumed", _steps, result.Trace.Result.Count, Candidates.Length);
    }

    private void ShowCandidates(MemoryScanResult result, uint? address)
    {
        Candidates = Enumerable.Range(0, Math.Min(result.Count, DisplayLimit))
            .Select(index => new CandidateRow(
                result.AddressAt(index),
                Row(result, index)))
            .ToArray();
        ShowStage();
        ShowResults();

        // Cleared first: an equal row of the new scan is still another
        // row, and pointers found in the old one do not carry over.
        Selected = null;
        Selected = Candidates.FirstOrDefault(row => row.Address == address) ?? Candidates.FirstOrDefault();
    }

    private void StartOver()
    {
        Reset();
        Status = Get("Ready");
    }

    private void ShowSource()
    {
        OnChange(nameof(SourceTitle));
        OnChange(nameof(SourceNote));
        OnChange(nameof(SessionIdentity));
        OnChange(nameof(Connected));
        OnChange(nameof(Guide));
        ShowGame();
        Refresh();
    }

    private bool CanStart() => !Busy && !_closed && _source.Session is not null;

    private bool CanRefine() =>
        CanStart() && _trace is not null && _trace.Result.Format.Type == ValueType.Type && Filter.Kind != MemoryScanKind.Unknown;

    private void SelectionChanged()
    {
        _selection++;
        _cancel?.Cancel();
        NextCmd.RaiseCan();
    }

    private Task ScanAsync(bool first) => RunAsync(async (sweep, progress, token) =>
    {
        var clock = Stopwatch.StartNew();
        var prior = first ? null : _trace;
        var (format, filter) = ReadFilter(prior?.Result.Format);
        var step = prior is null
            ? await sweep.FirstAsync(
                format, filter, format.Type == MemoryValueType.BytePattern ? 1 : format.Width, progress, Held, token)
            : await sweep.NextAsync(_step!, filter, progress, token);
        var next = prior is null
            ? ValueDiscovery.Begin(step.Session, step.Result, step.Sequence)
            : prior.Refine(step.Session, step.Sequence, step.Result, filter, Observation(filter.Kind));
        return () =>
        {
            if (!sweep.Session.IsCurrent(step.Mark))
            {
                throw new GuestSnapshotException(GuestSnapshotError.SessionChanged, "The session ended before its result was shown.");
            }

            _step = step;
            _steps = first ? 1 : _steps + 1;
            _trace = next;
            Saw(next.Result.Format, filter, first);
            var result = next.Result;
            ShowCandidates(result, Selected?.Address);
            // The separator is translated: a middle dot reads as a digit in an
            // Arabic line and glued the two counts on either side of it into one
            // token (seen on screen, 2026-12-24).
            Status = UiText.Fmt("Discovery.Results", _steps, result.Count, Candidates.Length, result.Unread) +
                     UiText.GetText("Discovery.Separator") +
                     UiText.Fmt("Discovery.Elapsed", clock.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture));
        };
    });

    private Task FindPointersAsync() => RunAsync(async (sweep, progress, token) =>
    {
        var step = _step!;
        var row = Selected!;
        var module = _source.PointerModule;
        var known = KnownChains(step, out var note);
        var found = await sweep.FindPointersAsync(module, row.Address, PointerWindows, PointerDepth, known, progress, Held, token);
        return () =>
        {
            if (!ReferenceEquals(Selected, row) || !ReferenceEquals(_step, step))
            {
                return;
            }

            note = Remember(step, found, note);
            ShowPointers(found);
            var all = All(found).Count();
            Status = string.Join(" ", new[]
            {
                found.Held.Count > 0 ? UiText.Fmt("Discovery.Analysis.Confirmed", all, found.Held.Count)
                    : all > 0 ? UiText.Fmt("Discovery.PointerResults", all)
                    : Get("PointerResults.None"),
                PointerLimits(found, note)
            }.Where(part => part.Length > 0));
        };
    });

    // What the shown result keeps in memory until another one replaces it.
    private long Held => _step?.Result.Bytes ?? 0;

    // One operation at a time. The work returns its publication, which runs
    // only when nothing was cancelled, changed or closed meanwhile.
    private async Task RunAsync(Func<GuestSweep, IProgress<GuestSweepProgress>, CancellationToken, Task<Action>> work)
    {
        using var request = new CancellationTokenSource();
        _cancel = request;
        var selection = _selection;
        Status = Get("Working");
        ErrorDetail = string.Empty;
        ShowProgress(null);

        // Arrives on this thread; what comes after the end is ignored.
        var progress = new Progress<GuestSweepProgress>(value =>
        {
            if (ReferenceEquals(_cancel, request))
            {
                ShowProgress(value);
            }
        });
        Refresh();
        try
        {
            var publish = await work(_source.Sweep!, progress, request.Token);
            request.Token.ThrowIfCancellationRequested();
            publish();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            Status = Get(selection == _selection ? "Canceled" : "SelectionChanged");
        }
        catch (GuestSnapshotException ex)
        {
            // The boot these results came from is gone or was never this game.
            if (ex.Error is GuestSnapshotError.SessionChanged or GuestSnapshotError.BootChanged or
                GuestSnapshotError.NoRunningBoot or GuestSnapshotError.IdentityMismatch or GuestSnapshotError.ProvenanceMismatch)
            {
                Reset();
            }

            Status = Get($"Error.{ex.Error}");
            ErrorDetail = $"{ex.Error}: {ex.Message}";
        }
        catch (WriterWatchException ex)
        {
            Status = Get("Verify.Error." + ex.Error);
            ErrorDetail = $"{ex.Error}: {ex.Message}";
        }
        catch (MemoryScanLimitException ex)
        {
            Status = Get("Limit." + ex.Limit);
            ErrorDetail = ex.Message;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            Status = Get("Invalid");
        }
        catch (Exception ex)
        {
            // Nothing was published; the earlier results are still their own.
            Status = UiText.Fmt("Discovery.Failed", ex.Message);
        }
        finally
        {
            _cancel = null;
            ShowProgress(null);
            Refresh();
        }
    }

    private void ShowProgress(GuestSweepProgress? value)
    {
        _progress = value;
        OnChange(nameof(ProgressKnown));
        OnChange(nameof(ProgressPercent));
        OnChange(nameof(ProgressText));
    }

    // Read before anything is acquired: a malformed operand costs no snapshot.
    // A byte pattern is as long as the first one typed; later scans keep that.
    private (MemoryScanFormat Format, MemoryScanFilter Filter) ReadFilter(MemoryScanFormat? earlier)
    {
        var kind = Filter.Kind;
        var type = ValueType.Type;
        var operand = TakesValue(kind) ? Parse(Operand) : [];
        var upper = kind == MemoryScanKind.Between ? Parse(Upper) : [];
        var format = earlier ?? new MemoryScanFormat(
            type, type == MemoryValueType.BytePattern && operand.Length > 0 ? operand.Length : PatternWidth);
        return TakesValue(kind) && operand.Length != format.Width
            ? throw new FormatException("The operand has another width.")
            : (format, new MemoryScanFilter(kind, operand, upper));

        byte[] Parse(string text)
        {
            if (HexInput || type == MemoryValueType.BytePattern)
            {
                return Convert.FromHexString(text.Replace(" ", string.Empty, StringComparison.Ordinal));
            }

            return MemoryValueText.TryParse(type, text, out var bytes)
                ? bytes
                : throw new FormatException("The operand is not a number of this type.");
        }
    }

    private static string Row(MemoryScanResult result, int index)
    {
        var bytes = result.ValueAt(index);
        var hex = Convert.ToHexString(bytes);
        return MemoryValueText.Format(result.Format.Type, bytes) is { } number
            ? $"0x{result.AddressAt(index):X8}   {number}   ({hex})"
            : $"0x{result.AddressAt(index):X8}   {hex}";
    }

    private static bool TakesValue(MemoryScanKind kind) =>
        kind is MemoryScanKind.Exact or MemoryScanKind.GreaterThan or MemoryScanKind.LessThan or MemoryScanKind.Between;

    private bool Accepts(MemoryScanKind kind) =>
        (HasTrace ? kind != MemoryScanKind.Unknown : kind == MemoryScanKind.Unknown || TakesValue(kind)) &&
        (ValueType.Type != MemoryValueType.BytePattern ||
         kind is MemoryScanKind.Unknown or MemoryScanKind.Exact or MemoryScanKind.Changed or MemoryScanKind.Unchanged);

    // The filter is the user's statement about what they did to the game.
    private static DiscoveryObservation Observation(MemoryScanKind kind) => kind switch
    {
        MemoryScanKind.Changed or MemoryScanKind.Increased or MemoryScanKind.Decreased => DiscoveryObservation.ControlledChange,
        MemoryScanKind.Unchanged => DiscoveryObservation.UnchangedControl,
        _ => DiscoveryObservation.Other
    };

    private void Reset()
    {
        _trace = null;
        _step = null;
        _steps = 0;
        Candidates = [];
        ShowStage();
        ShowResults();
        Selected = null;
        Refresh();
    }

    // A filter the new stage does not offer is replaced. That is not a choice
    // of the user, so it discards nothing.
    private void ShowStage()
    {
        if (!Accepts(_filter.Kind))
        {
            _filter = Filters.Single(item => item.Kind == (HasTrace ? MemoryScanKind.Changed : MemoryScanKind.Exact));
        }

        OnChange(nameof(HasTrace));
        OnChange(nameof(StageFilters));
        OnChange(nameof(Filter));
        OnChange(nameof(NeedsOperand));
        OnChange(nameof(NeedsUpper));
        OnChange(nameof(Guide));
    }

    private void ShowResults()
    {
        OnChange(nameof(Candidates));
        OnChange(nameof(SessionIdentity));
        OnChange(nameof(SnapshotStatus));
        OnChange(nameof(EvidenceDetail));
        ShowCoverage();
    }

    private void ShowCoverage()
    {
        OnChange(nameof(Coverage));
        OnChange(nameof(Excluded));
    }

    // Whole MiB when there are many, so that a small area is not shown as zero.
    private static string Size(long bytes) =>
        UiText.Fmt("Discovery.Size", (bytes / 1048576d).ToString(bytes >= 10 * 1048576 ? "0" : "0.##", CultureInfo.InvariantCulture));

    private void ShowPointers(PointerSearch found) =>
        ShowPointers([.. All(found).Take(DisplayLimit)
            .Select(chain => new PointerRow(chain, PointerText(chain)))]);

    private void ShowPointers(PointerRow[] rows)
    {
        Pointers = rows;
        OnChange(nameof(Pointers));
        SelectedPointer = null;
    }

    private void Refresh()
    {
        OnChange(nameof(Busy));
        FirstCmd.RaiseCan();
        NextCmd.RaiseCan();
        PointerCmd.RaiseCan();
        AnalyzeCmd.RaiseCan();
        VerifyCmd.RaiseCan();
        CancelCmd.RaiseCan();
        NewCmd.RaiseCan();
        ConnectCmd.RaiseCan();
    }

    private static string Get(string key) => UiText.GetText("Discovery." + key);
}
