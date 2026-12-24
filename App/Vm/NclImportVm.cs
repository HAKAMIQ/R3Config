using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using R3Config.Application;
using R3Config.Lang;
using R3Config.Mdl;
using R3Config.Svc;

namespace R3Config.Vm;

public sealed record NclDialectChoice(
    string Name,
    NclDialect Value)
{
    // A screen reader reads the row by this text.
    public override string ToString() => Name;
}

// The two NCL sources the dialog offers. The built-in corpus needs no file and
// no dialect question; an external file needs both. Selecting one is the second
// step of the flow, before any source-specific control is shown.
public sealed record NclSourceChoice(
    string Name,
    bool IsExternal)
{
    // A screen reader reads the row by this text.
    public override string ToString() => Name;
}

// The exact running boot a live result is measured against: the RPCS3 process
// (start time and, when known, PID), the boot's reproducible position and line
// record in that log instance, and the identity and executable hash it logged.
internal sealed record NclLiveBinding(
    int? ProcessId,
    DateTime StartedUtc,
    long BootOffset,
    string BootPrefixSha256,
    string BootRecordSha256,
    string Serial,
    string AppVersion,
    string PpuHash);

// What an eligibility or preview result was bound to when its evidence was
// taken. Generation counts every evidence change the dialog observed; Live is
// the running boot, or null for an offline log identified by its content, size
// and time. LogSha256 is null only for a log above the evidence limit.
internal sealed record NclEvidenceBinding(
    long Generation,
    string LogPath,
    NclLiveBinding? Live,
    long LogLength,
    DateTime LogWriteUtc,
    string? LogSha256 = null);

// One selector per referenced Artemis option placeholder. The user picks by
// Label; Selected.Value keeps the canonical raw source value that is handed to
// conversion, so nothing is ever inferred from the displayed text.
public sealed class NclOptionSelectorVm : VmBase
{
    // A screen reader reads the row by this text.
    public override string ToString() => Caption;

    private readonly Action _onChanged;
    private NclManagedPatchOptionChoice? _selected;

    public NclOptionSelectorVm(
        NclManagedPatchOptionSet set,
        Action onChanged)
    {
        ArgumentNullException.ThrowIfNull(set);
        PlaceholderId = set.PlaceholderId;
        Choices = set.Choices;
        _onChanged = onChanged;
    }

    public int PlaceholderId { get; }

    public IReadOnlyList<NclManagedPatchOptionChoice> Choices { get; }

    public string Caption =>
        UiText.Fmt(
            "Patch.Ncl.Options.Caption",
            new string('Z', PlaceholderId));

    public bool HasSelection => _selected is not null;

    public NclManagedPatchOptionChoice? Selected
    {
        get => _selected;
        set
        {
            if (Set(ref _selected, value))
            {
                OnChange(nameof(HasSelection));
                _onChanged();
            }
        }
    }
}

public sealed class NclImportVm : VmBase
{
    private readonly AppFlow _flow;
    private readonly Rpcs3InstallDescriptor _install;
    private Rpcs3GameDescriptor _game;
    private readonly INclEvidenceHost? _host;
    private readonly string _gameTitle;
    private readonly PatMatch[] _enabledMatches;
    private readonly Func<bool> _isRpcs3Running;
    private readonly Func<string, string, bool> _confirm;
    private readonly Func<string?> _pickFile;
    private string LogPath =>
        Rpcs3LogLocator.PreferredExistingPlainLogPath(_install);
    private readonly string? _version;

    private string _filePath = string.Empty;
    private NclDialectChoice? _selectedDialect;
    private NclManagedPatchCheatChoice? _selectedCheat;
    private string? _selectedRunKey;
    private string _inspectionStatus = string.Empty;
    private IReadOnlyList<TextFragment> _sourceNoticeFragments = [];
    private string _cheatHint = string.Empty;
    private string _runKeyHint = string.Empty;
    private string _previewStatus = string.Empty;
    private string _resMsg = string.Empty;
    private NclManagedPatchInspection? _inspection;
    private NclCorpusLookupResult? _bundledLookup;
    private NclManagedPatchPreview? _preview;
    private bool _isExternalSource;
    private bool _applied;
    private bool _isBusy;
    private bool _initialized;
    private string _details = string.Empty;
    private readonly AsyncCmd _inspectCmd;
    private readonly AsyncCmd _runKeysCmd;
    private bool _sessionMissing;
    private bool _gameMissing;
    private bool _recomputePending;
    private bool _hostWasRunning;
    private bool _detached;
    private bool _evidenceNeeded;
    private bool _evidenceCannotHelp;
    private bool _hasMatchingDefinitions;
    private readonly NclLiveEvidenceMonitor? _live;
    private string _liveStatus = string.Empty;
    private Guid? _liveSessionId;
    private long _liveMeasuredOffset = -1;
    private NclLiveBinding? _liveBinding;
    private NclEvidenceBinding? _previewBinding;
    private long _evidenceGeneration;

    public NclImportVm(
        AppFlow flow,
        Rpcs3InstallDescriptor install,
        Rpcs3GameDescriptor game,
        string gameTitle,
        IReadOnlyList<PatMatch> enabledMatches,
        Func<bool>? isRpcs3Running = null,
        Func<string, string, bool>? confirm = null,
        Func<string?>? pickFile = null,
        INclEvidenceHost? host = null,
        TimeSpan? liveInterval = null,
        TimeSpan? liveTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(install);
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(enabledMatches);

        _flow = flow;
        _install = install;
        _game = game;
        _gameTitle = string.IsNullOrWhiteSpace(gameTitle)
            ? game.Title
            : gameTitle;
        _enabledMatches = enabledMatches.ToArray();
        _isRpcs3Running = isRpcs3Running ??
            Rpcs3InstallService.IsR3;
        _confirm = confirm ??
            UiDlg.Confirm;
        _pickFile = pickFile ??
            (() => UiDlg.PickNcl(FilePath));
        _version = PatVer.Norm(game.Version);

        Dialects =
        [
            new NclDialectChoice(
                UiText.GetText("Patch.Ncl.Dialect.Artemis"),
                NclDialect.ArtemisPs3),
            new NclDialectChoice(
                UiText.GetText("Patch.Ncl.Dialect.NetCheat"),
                NclDialect.NetCheat453)
        ];

        Sources =
        [
            new NclSourceChoice(
                UiText.GetText("Patch.Ncl.Corpus.Source"),
                false),
            new NclSourceChoice(
                UiText.GetText("Patch.Ncl.External.Source"),
                true)
        ];

        RunKeys = BuildPpuRunKeys(game);
        _host = host;

        PickCmd = new RelayCmd(Pick, () => CanEdit);
        _inspectCmd = new AsyncCmd(() => RunOperationAsync(Inspect), () => CanEdit);
        _runKeysCmd = new AsyncCmd(
            () => RunOperationAsync(RecomputeRunKeys),
            () => CanEdit);
        UseBundledCmd = new AsyncCmd(
            () => RunOperationAsync(LoadBundled),
            () => CanEdit && IsExternalSource);
        PreviewCmd = new AsyncCmd(
            () => RunOperationAsync(PreviewConversion),
            () => CanEdit && CanPreview());
        ApplyCmd = new AsyncCmd(
            () => RunOperationAsync(Apply),
            () => CanEdit && HasPreview);
        CloseCmd = new RelayCmd(
            () => CloseReq?.Invoke(this, false),
            () => !IsBusy);
        EvidenceLaunchCmd = new RelayCmd(
            () => _host?.LaunchCmd.Execute(null),
            () => EvidenceActionable && _hasMatchingDefinitions &&
                  _host!.ShowLaunch && _host.LaunchCmd.CanRun(null));
        EvidenceCaptureCmd = new RelayCmd(
            () => _host?.CaptureCmd.Execute(null),
            () => EvidenceActionable && _evidenceNeeded &&
                  _host!.ShowCapture && _host.CaptureCmd.CanRun(null));
        EvidenceRefreshCmd = new RelayCmd(
            RefreshEvidence,
            () => EvidenceActionable && _hasMatchingDefinitions &&
                  _host!.ShowRefresh && _host.RefreshCmd.CanRun(null));

        if (_host is not null)
        {
            _hostWasRunning = _host.IsRpcs3Running;
            if (_hostWasRunning)
            {
                RunKeys = [];
            }

            _host.StateChanged += OnHostStateChanged;
            _host.EvidenceRefreshed += OnHostEvidenceRefreshed;
            _live = new NclLiveEvidenceMonitor(
                _host,
                () => (_game.Serial, _game.Version, LogPath),
                () => _detached || !CanEdit,
                OnLiveTick,
                liveInterval,
                liveTimeout,
                OnLiveFault);
        }

        RefreshPrerequisites();

        // RPCS3 already runs when the dialog opens: its session is read now.
        if (_hostWasRunning)
        {
            _live?.Start();
        }
    }

    // Stops listening to the main window and withdraws the evidence demand.
    // Safe to call more than once; the dialog calls it when it closes.
    public void Detach()
    {
        if (_detached || _host is null)
        {
            return;
        }

        _detached = true;
        _live?.Shutdown();
        _host.StateChanged -= OnHostStateChanged;
        _host.EvidenceRefreshed -= OnHostEvidenceRefreshed;
        _host.SetEvidenceDemand(false);
    }

    public event EventHandler<bool>? CloseReq;

    public NclSourceChoice[] Sources { get; }

    public NclDialectChoice[] Dialects { get; }

    public ObservableCollection<NclManagedPatchCheatChoice> Cheats { get; } = [];

    public ObservableCollection<NclOptionSelectorVm> OptionSelectors { get; } = [];

    public bool HasOptionSelectors => OptionSelectors.Count > 0;

    public string OptionHint =>
        HasOptionSelectors
            ? UiText.GetText("Patch.Ncl.Options.Required")
            : string.Empty;

    // Every PPU executable the game's hash evidence knows about. This is the
    // candidate set that address-domain evidence is applied to; it is never
    // what the user chooses from.
    public IReadOnlyList<string> RunKeys { get; private set; }

    // The subset whose proven file-backed ranges actually contain every write
    // of the selected cheat/option instance. Only these are ever presented.
    public ObservableCollection<string> EligibleRunKeys { get; } = [];

    public RelayCmd PickCmd { get; }

    public AsyncCmd UseBundledCmd { get; }

    public AsyncCmd PreviewCmd { get; }

    public AsyncCmd ApplyCmd { get; }

    public RelayCmd CloseCmd { get; }

    // The dialog's own operation, or analysis / fingerprint capture running in
    // the main window: either way the game list is not stable to edit against.
    public bool IsBusy => _isBusy || HostBusy;

    private bool HostBusy => _host is { IsBusy: true } && !_detached;

    public bool CanEdit => !IsBusy && !_applied;

    public string Details
    {
        get => _details;
        private set => Set(ref _details, value);
    }

    public Task CurrentOperation { get; private set; } = Task.CompletedTask;

    public Task InitializeAsync()
    {
        if (_initialized || IsBusy)
        {
            return CurrentOperation;
        }

        _initialized = true;
        return RunOperationAsync(LoadBundled);
    }

    private Task RunOperationAsync(Func<Task> operation)
    {
        if (!CanEdit)
        {
            return CurrentOperation;
        }

        CurrentOperation = RunBusyAsync(operation);
        return CurrentOperation;
    }

    private async Task RunBusyAsync(Func<Task> operation)
    {
        _isBusy = true;
        OnChange(nameof(IsBusy));
        OnChange(nameof(CanEdit));
        RefreshCommands();
        try
        {
            await operation();
        }
        finally
        {
            _isBusy = false;
            OnChange(nameof(IsBusy));
            OnChange(nameof(CanEdit));
            RefreshCommands();
        }

        if (_applied)
        {
            CloseReq?.Invoke(this, true);
            return;
        }

        // Evidence changed while this operation held the dialog: measure again
        // against the current game before anything can be previewed.
        if (_recomputePending && CanEdit)
        {
            _recomputePending = false;
            await RunBusyAsync(RecomputeRunKeys);
        }
    }

    private void SetCheat(NclManagedPatchCheatChoice? value)
    {
        if (Set(ref _selectedCheat, value, nameof(SelectedCheat)))
        {
            RebuildOptionSelectors();
            UpdateCheatHint();
            InvalidatePreview();
        }
    }

    // One selector per referenced placeholder id, never a default choice.
    private void RebuildOptionSelectors()
    {
        OptionSelectors.Clear();

        if (_selectedCheat is not null)
        {
            foreach (var set in _selectedCheat.RequiredOptions)
            {
                OptionSelectors.Add(
                    new NclOptionSelectorVm(
                        set,
                        OnOptionSelectionChanged));
            }
        }

        OnChange(nameof(HasOptionSelectors));
        OnChange(nameof(OptionHint));
    }

    // Changing any option immediately discards the current Preview, so a stale
    // Preview can never be applied against bytes it did not produce.
    private void OnOptionSelectionChanged()
    {
        InvalidatePreview();
        OnChange(nameof(RequiresPpuRunKey));

        // A different option value produces different bytes at the same
        // addresses, and an incomplete selection produces none at all, so PPU
        // eligibility is recomputed rather than carried over.
        _runKeysCmd.Execute(null);
    }

    // Null until every referenced placeholder has an explicit selection.
    private NclOptionSelection? BuildOptionSelection()
    {
        if (_selectedCheat is null ||
            OptionSelectors.Count == 0)
        {
            return null;
        }

        var values = new Dictionary<int, string>();
        foreach (var selector in OptionSelectors)
        {
            if (selector.Selected is null)
            {
                return null;
            }

            values[selector.PlaceholderId] = selector.Selected.Value;
        }

        return new NclOptionSelection(_selectedCheat.Index, values);
    }

    public string GameTitle => _gameTitle;

    public string GameIdentity => $"{_game.Serial} | {_version ?? UiText.GetText("Ui.Unknown")}";

    // The current game's own application version, exposed on its own so a
    // version-mismatch item template can bind it without re-parsing GameIdentity.
    public string GameVersion => _version ?? UiText.GetText("Ui.Unknown");

    public string GameSummary =>
        UiText.Fmt(
            "Patch.Ncl.GameSummary",
            _gameTitle,
            _game.Serial,
            _version ?? UiText.GetText("Ui.Unknown"));

    public bool IsExternalSource
    {
        get => _isExternalSource;
        private set
        {
            if (Set(ref _isExternalSource, value))
            {
                OnChange(nameof(IsBundledSource));
                OnChange(nameof(SelectedSource));
                OnChange(nameof(RequiresPpuRunKey));
            }
        }
    }

    public bool IsBundledSource => !IsExternalSource;

    // Derived from IsExternalSource rather than duplicated into a second field,
    // so the picker can never disagree with the source the operations used.
    public NclSourceChoice? SelectedSource
    {
        get => Sources.FirstOrDefault(item =>
            item.IsExternal == IsExternalSource);
        set
        {
            if (!CanEdit ||
                value is null ||
                value.IsExternal == IsExternalSource)
            {
                return;
            }

            if (value.IsExternal)
            {
                UseExternalSource();
            }
            else
            {
                // Choosing the built-in database is itself the load: the user
                // never browses for a file and never sees a corpus path.
                UseBundledCmd.Execute(null);
            }
        }
    }

    // A cheat can only come from a source that already verified it: an
    // inspected external file, or a discovered bundled candidate.
    private bool IsSourceReady =>
        IsExternalSource
            ? _inspection?.IsOk == true &&
              SelectedDialect is not null &&
              File.Exists(FilePath) &&
              SelectedCheat is not { CanConvert: false }
            : SelectedCheat is
              {
                  CanConvert: true,
                  BundledCandidate: not null
              };

    // Every NCL cheat R3Config emits is written against one exact PPU
    // executable hash. Which executables can carry it is decided by the
    // concrete writes of the resolved instance, so the stage only becomes
    // meaningful once the cheat and every required option are known - and it is
    // meaningless before that. Discovering or importing NCL never depends on it.
    public bool RequiresPpuRunKey =>
        SelectedCheat is not null &&
        IsSourceReady &&
        OptionSelectors.All(item => item.HasSelection);

    public string FilePath
    {
        get => _filePath;
        private set => Set(ref _filePath, value);
    }

    public NclDialectChoice? SelectedDialect
    {
        get => _selectedDialect;
        set
        {
            if (!CanEdit || !Set(ref _selectedDialect, value))
            {
                return;
            }

            InvalidatePreview();

            if (!IsExternalSource)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(FilePath) &&
                value is not null)
            {
                _inspectCmd.Execute(null);
            }
            else
            {
                InspectionStatus =
                    UiText.GetText(
                        string.IsNullOrWhiteSpace(FilePath)
                            ? "Patch.Ncl.ChooseFileFirst"
                            : "Patch.Ncl.ChooseDialect");
            }
        }
    }

    public NclManagedPatchCheatChoice? SelectedCheat
    {
        get => _selectedCheat;
        set
        {
            if (CanEdit && Set(ref _selectedCheat, value))
            {
                RebuildOptionSelectors();
                UpdateCheatHint();
                InvalidatePreview();

                // A different cheat produces a different write set, so which
                // PPU executables can carry it has to be measured again.
                _runKeysCmd.Execute(null);
            }
        }
    }

    public string? SelectedRunKey
    {
        get => _selectedRunKey;
        set
        {
            if (!CanEdit)
            {
                return;
            }

            // A key that address-domain evidence did not prove for this exact
            // instance can never become the selection, however it was offered.
            if (value is not null &&
                !EligibleRunKeys.Contains(
                    value,
                    StringComparer.OrdinalIgnoreCase))
            {
                return;
            }

            if (Set(ref _selectedRunKey, value))
            {
                InvalidatePreview();
            }
        }
    }

    public string InspectionStatus
    {
        get => _inspectionStatus;
        private set => Set(ref _inspectionStatus, value);
    }

    public string SourceNotice
    {
        get => TextFragments.PlainText(SourceNoticeFragments);
        private set => SourceNoticeFragments = [new TextFragment(value)];
    }

    public IReadOnlyList<TextFragment> SourceNoticeFragments
    {
        get => _sourceNoticeFragments;
        private set
        {
            if (Set(ref _sourceNoticeFragments, value))
            {
                OnChange(nameof(SourceNotice));
            }
        }
    }

    public string CheatHint
    {
        get => _cheatHint;
        private set => Set(ref _cheatHint, value);
    }

    public string RunKeyHint
    {
        get => _runKeyHint;
        private set => Set(ref _runKeyHint, value);
    }

    public string PreviewStatus
    {
        get => _previewStatus;
        private set => Set(ref _previewStatus, value);
    }

    public string ResMsg
    {
        get => _resMsg;
        private set => Set(ref _resMsg, value);
    }

    public bool HasPreview =>
        _preview?.IsOk == true &&
        _preview.Code == NclManagedPatchPreviewCode.Success;

    // Switching to the external source clears everything the built-in corpus
    // produced and asks for nothing on its own: no file dialog opens until the
    // user explicitly chooses "Choose NCL file".
    private void UseExternalSource()
    {
        IsExternalSource = true;
        FilePath = string.Empty;
        _bundledLookup = null;
        _inspection = null;
        Cheats.Clear();
        SetCheat(null);
        ClearRunKeyEligibility();
        _selectedDialect = null;
        OnChange(nameof(SelectedDialect));
        SourceNotice =
            UiText.GetText("Patch.Ncl.External.SourceNotice");
        CheatHint = string.Empty;
        InspectionStatus =
            UiText.GetText("Patch.Ncl.ChooseFileFirst");
        InvalidatePreview();
        RefreshCommands();
    }

    private void Pick()
    {
        var path = _pickFile();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        IsExternalSource = true;
        FilePath = path;
        _bundledLookup = null;
        _inspection = null;
        Cheats.Clear();
        SetCheat(null);
        ClearRunKeyEligibility();
        SelectedDialect = null;
        SourceNotice =
            UiText.GetText("Patch.Ncl.External.SourceNotice");
        CheatHint = string.Empty;
        InspectionStatus =
            UiText.GetText("Patch.Ncl.ChooseDialect");
        InvalidatePreview();
        RefreshCommands();
    }

    // A bundled candidate already carries the placeholder ids its code
    // references and the option sets that declare them, both recorded by the
    // parser at discovery. Mapping them here lets the existing OptionSelectors
    // machinery drive a bundled cheat exactly as it drives an external one.
    // CA1859: the concrete List is the real result type of this private helper.
    private static List<NclManagedPatchOptionSet> DescribeBundledOptions(
        NclCorpusCheatCandidate candidate)
    {
        var ids = candidate.RequiredOptionIds;
        var sets = candidate.RequiredOptionSets;
        if (ids.Count == 0 ||
            ids.Count != sets.Count)
        {
            return [];
        }

        var described = new List<NclManagedPatchOptionSet>(ids.Count);
        for (var index = 0; index < ids.Count; index++)
        {
            if (sets[index].Values.Count == 0)
            {
                return [];
            }

            described.Add(
                new NclManagedPatchOptionSet(
                    ids[index],
                    [.. sets[index].Values.Select(item =>
                        new NclManagedPatchOptionChoice(
                            item.Value,
                            item.Label))]));
        }

        return described;
    }

    private async Task LoadBundled()
    {
        IsExternalSource = false;
        FilePath = string.Empty;
        _inspection = null;
        _bundledLookup = null;
        Cheats.Clear();
        SetCheat(null);
        ClearRunKeyEligibility();
        _selectedDialect = Dialects
            .Single(item =>
                item.Value == NclDialect.ArtemisPs3);
        OnChange(nameof(SelectedDialect));
        InvalidatePreview();

        if (string.IsNullOrWhiteSpace(_version))
        {
            InspectionStatus =
                UiText.GetText("Patch.Ncl.NoVersion");
            SourceNotice = string.Empty;
            CheatHint = string.Empty;
            RefreshCommands();
            return;
        }

        try
        {
            _bundledLookup = await Task.Run(() => _flow.DiscoverBundledNcl(
                _game.Serial,
                _version,
                _game.Title));
            Details = _bundledLookup.Code.ToString();
        }
        catch (Exception)
        {
            Details = string.Empty;
            InspectionStatus =
                UiText.GetText("Patch.Ncl.Corpus.Unavailable");
            SourceNotice = string.Empty;
            CheatHint = string.Empty;
            RefreshCommands();
            return;
        }

        AddCheats(
            [.. _bundledLookup.Cheats.Select(candidate =>
                new NclManagedPatchCheatChoice(
                    candidate.PrimarySource.CheatIndex,
                    candidate.Name,
                    candidate.Author,
                    candidate.Notes,
                    candidate,
                    DescribeBundledOptions(candidate))),
             .. _bundledLookup.OtherVersionCheats.Select(candidate =>
                new NclManagedPatchCheatChoice(
                    candidate.PrimarySource.CheatIndex,
                    candidate.Name,
                    candidate.Author,
                    candidate.Notes,
                    candidate,
                    DescribeBundledOptions(candidate)))]);

        var exactCount = _bundledLookup.Cheats.Count;
        var otherVersionCount = _bundledLookup.OtherVersionCheats.Count;
        InspectionStatus = _bundledLookup.Code switch
        {
            NclCorpusLookupCode.Success =>
                UiText.Fmt(
                    "Patch.Ncl.Corpus.Ready",
                    exactCount),
            NclCorpusLookupCode.NoExactTarget when otherVersionCount > 0 =>
                UiText.GetText("Patch.Ncl.Corpus.VersionMismatchShort"),
            NclCorpusLookupCode.NoExactTarget =>
                UiText.GetText("Patch.Ncl.Corpus.None"),
            NclCorpusLookupCode.NoStaticCandidates =>
                UiText.GetText("Patch.Ncl.Corpus.NoStatic"),
            _ =>
                UiText.GetText("Patch.Ncl.Corpus.Unavailable")
        };

        var notices = new List<TextFragment>();
        if (otherVersionCount > 0)
        {
            var sourceVersions = _bundledLookup.OtherVersionCheats
                .Select(c => c.Version)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            notices.Add(new TextFragment(
                UiText.Fmt(
                    "Patch.Ncl.Corpus.CurrentVersionLine",
                    _version ?? UiText.GetText("Ui.Unknown"))));
            notices.Add(new TextFragment(Environment.NewLine));
            notices.Add(new TextFragment(
                UiText.Fmt(
                    "Patch.Ncl.Corpus.SourceVersionLine",
                    string.Join(UiText.GetText("Ui.ListSeparator"), sourceVersions))));
            notices.Add(new TextFragment(Environment.NewLine));
            notices.Add(new TextFragment(
                UiText.Fmt(
                    "Patch.Ncl.Corpus.CompatibilityStatusLine",
                    UiText.GetText("Patch.Ncl.Cheat.VersionMismatchStatus"))));
        }

        if (_bundledLookup.OtherVersions.Count > 0)
        {
            notices.AddRange(TextFragments.TechnicalList(
                UiText.GetText("Patch.Ncl.Corpus.OtherVersions"),
                _bundledLookup.OtherVersions));
        }

        if (_bundledLookup.Conflicts.Count > 0)
        {
            if (notices.Count > 0)
            {
                notices.Add(new TextFragment(Environment.NewLine));
            }

            notices.Add(new TextFragment(
                UiText.Fmt(
                    "Patch.Ncl.Corpus.Conflicts",
                    _bundledLookup.Conflicts.Count)));
        }

        if (notices.Count == 0)
        {
            notices.Add(new TextFragment(
                UiText.GetText("Patch.Ncl.Corpus.SourceNotice")));
        }

        SourceNoticeFragments = notices.ToArray();

        ApplyCheatSelection();
        await RecomputeRunKeys();
    }

    private async Task Inspect()
    {
        Cheats.Clear();
        SetCheat(null);
        ClearRunKeyEligibility();
        _inspection = null;

        if (SelectedDialect is null)
        {
            InspectionStatus =
                UiText.GetText("Patch.Ncl.ChooseDialect");
            CheatHint = string.Empty;
            RefreshCommands();
            return;
        }

        if (string.IsNullOrWhiteSpace(_version))
        {
            InspectionStatus =
                UiText.GetText("Patch.Ncl.NoVersion");
            CheatHint = string.Empty;
            RefreshCommands();
            return;
        }

        try
        {
            var path = FilePath;
            var dialect = SelectedDialect.Value;
            _inspection = await Task.Run(() => _flow.InspectNcl(
                path,
                dialect,
                _game.Serial,
                _version));
            Details = _inspection.Code.ToString();
        }
        catch (Exception)
        {
            Details = string.Empty;
            InspectionStatus =
                UiText.GetText("Patch.Ncl.ParseFailed");
            CheatHint = string.Empty;
            RefreshCommands();
            return;
        }

        if (!_inspection.IsOk)
        {
            // A file whose definitions all need something else is still listed,
            // each with its real status, so nothing is silently hidden.
            AddCheats(_inspection.AllCheats);
            InspectionStatus =
                InspectionError(_inspection.Code);
            SourceNotice = string.Empty;
            CheatHint = string.Empty;
            ApplyCheatSelection();
            return;
        }

        AddCheats(_inspection.AllCheats);

        InspectionStatus = UiText.Fmt(
            "Patch.Ncl.InspectionReady",
            Cheats.Count(item => item.CanConvert),
            _inspection.TotalCheats);

        SourceNotice = _inspection.SourceHasExactTarget
            ? UiText.GetText("Patch.Ncl.IdentityExact")
            : UiText.GetText("Patch.Ncl.IdentityExplicitTarget");

        ApplyCheatSelection();
        await RecomputeRunKeys();
    }

    // A visible name is shown as it is written. Only a name that genuinely
    // occurs more than once in the same source is numbered, by its order of
    // appearance, so the user never sees the internal cheat index.
    private void AddCheats(
        IReadOnlyList<NclManagedPatchCheatChoice> choices)
    {
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var choice in choices)
        {
            totals[choice.Name] =
                totals.GetValueOrDefault(choice.Name) + 1;
        }

        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var choice in choices)
        {
            var ordinal = 0;
            if (totals[choice.Name] > 1)
            {
                ordinal = seen.GetValueOrDefault(choice.Name) + 1;
                seen[choice.Name] = ordinal;
            }

            Cheats.Add(choice with { DuplicateOrdinal = ordinal });
        }
    }

    // Auto-selection is only allowed when the source left exactly one valid
    // cheat. With several, the selection stays empty and the user chooses.
    //
    // SelectedCheat is republished unconditionally: Set(...) is silent when the
    // stored value did not change, while the WPF selector keeps showing
    // whatever it last displayed over a rebuilt list. Without this the dialog
    // could open with a cheat highlighted that this view model never accepted -
    // which is exactly how "AoB Combo Multiplier" appeared pre-selected.
    private void ApplyCheatSelection()
    {
        _selectedCheat = Cheats.Count == 1
            ? Cheats[0]
            : null;

        OnChange(nameof(SelectedCheat));
        RebuildOptionSelectors();
        InvalidatePreview();

        UpdateCheatHint();
    }

    private void UpdateCheatHint()
    {
        if (SelectedCheat is { CanConvert: false } unavailable)
        {
            CheatHint = UiText.GetText(
                unavailable.Status switch
                {
                    NclVerifyStat.RuntimeEvidenceRequired =>
                        "Patch.Ncl.CheatUnavailable.RuntimeEvidenceRequired",
                    NclVerifyStat.ConstantRuntimeRequired =>
                        "Patch.Ncl.CheatUnavailable.ConstantRuntimeRequired",
                    NclVerifyStat.NonExecutableMetadata =>
                        "Patch.Ncl.CheatUnavailable.NonExecutableMetadata",
                    NclVerifyStat.Unsupported =>
                        "Patch.Ncl.CheatUnavailable.Unsupported",
                    NclVerifyStat.Invalid =>
                        "Patch.Ncl.CheatUnavailable.Invalid",
                    _ =>
                        "Patch.Ncl.CheatUnavailable.ConversionRejected"
                });
            return;
        }

        CheatHint = Cheats.Count switch
        {
            0 => string.Empty,
            1 => UiText.GetText("Patch.Ncl.CheatSingle"),
            _ => UiText.Fmt(
                "Patch.Ncl.CheatMultiple",
                Cheats.Count)
        };
    }

    // PPU eligibility is recomputed from scratch whenever the source, the cheat
    // or an option changes, because each of those changes the concrete write
    // set and therefore which logged executables can carry it. Any previous
    // selection is dropped first, so an ineligible key can never survive.
    // No PPU key survives a change to what it was proven against.
    private void ClearRunKeyEligibility()
    {
        _sessionMissing = false;
        EligibleRunKeys.Clear();
        _selectedRunKey = null;
        OnChange(nameof(SelectedRunKey));
        RunKeyHint = string.Empty;
    }

    private async Task RecomputeRunKeys()
    {
        ClearRunKeyEligibility();
        InvalidatePreview();

        var cheat = SelectedCheat;
        if (!RequiresPpuRunKey ||
            cheat is null ||
            _version is null)
        {
            RunKeyHint = string.Empty;
            RefreshCommands();
            return;
        }

        if (RunKeys.Count == 0)
        {
            RunKeyHint = NoRunKeyHint();
            RefreshCommands();
            return;
        }

        if (!File.Exists(LogPath))
        {
            RunKeyHint = UiText.GetText("Patch.Ncl.LogMissing");
            RefreshCommands();
            return;
        }

        // Target.RunKey is deliberately empty: the candidates are what is being
        // measured, so no prior selection can pre-decide the answer.
        var target = new NclPpuConversionTarget(
            string.Empty,
            cheat.Name,
            _gameTitle,
            _game.Serial,
            _version,
            cheat.Author,
            cheat.Notes);

        var optionSelection = BuildOptionSelection();
        var candidates = RunKeys;
        var bundled = !IsExternalSource
            ? cheat.BundledCandidate
            : null;
        var dialect = SelectedDialect?.Value;
        var path = FilePath;
        var sourceSha256 = _inspection?.SourceSha256;
        var cheatIndex = cheat.Index;

        // One log, read once, for the whole measurement, bound to the boot or
        // log state it came from.
        var logPath = LogPath;
        var binding = await CaptureEvidenceBindingAsync(logPath);
        if (binding is null)
        {
            RunKeyHint = UiText.GetText("Patch.Ncl.EvidenceChanged");
            RefreshCommands();
            return;
        }

        NclRunKeyEligibilityResult? eligibility;
        try
        {
            await ProbeRace("acquired");
            eligibility = await Task.Run(() =>
            {
                if (bundled is not null)
                {
                    return _flow.DescribeBundledNclRunKeys(
                        new NclBundledManagedPatchRequest(
                            bundled,
                            logPath,
                            target,
                            optionSelection),
                        candidates);
                }

                if (dialect is null ||
                    string.IsNullOrWhiteSpace(sourceSha256))
                {
                    return null;
                }

                return _flow.DescribeNclRunKeys(
                    new NclPpuConversionFileRequest(
                        path,
                        logPath,
                        dialect.Value,
                        cheatIndex,
                        target,
                        sourceSha256,
                        optionSelection),
                    candidates);
            });
            await ProbeRace("published");
        }
        catch (Exception)
        {
            eligibility = null;
        }

        // A result measured against a boot or log that is no longer current, or
        // that was read from another one, is never published, eligible or not.
        if (eligibility?.Candidates.All(item =>
                item.EvidenceCode != NclPpuDomainEvidenceCode.Success ||
                OriginMatches(binding, item.EvidenceOrigin)) == false ||
            !await IsEvidenceCurrentAsync(binding))
        {
            ClearRunKeyEligibility();
            RunKeyHint = UiText.GetText("Patch.Ncl.EvidenceChanged");
            RefreshCommands();
            return;
        }

        if (eligibility is null ||
            !eligibility.IsOk)
        {
            RunKeyHint =
                UiText.GetText("Patch.Ncl.RunKeyUndetermined");
            RefreshCommands();
            return;
        }

        foreach (var runKey in eligibility.EligibleRunKeys)
        {
            EligibleRunKeys.Add(runKey);
        }

        if (EligibleRunKeys.Count == 0)
        {
            // A missing session of this game is not an incompatible cheat:
            // only when no candidate was ever measured against a session of
            // this game does the hint ask for a new session.
            _sessionMissing = IsSessionEvidenceMissing(eligibility.Candidates);
            RunKeyHint = _sessionMissing
                ? UiText.GetText("Patch.Ncl.RunKeyNoSession")
                : UiText.GetText("Patch.Ncl.RunKeyNoneEligible");

            // The primary line stays user-facing; the exact stage that excluded
            // each executable goes to the existing Details surface so the real
            // reason is never hidden.
            Details = RunKeyDetails(eligibility);
        }
        else if (EligibleRunKeys.Count == 1)
        {
            // Evidence, not a guess: exactly one logged executable's proven
            // file-backed ranges contain every write of this instance.
            _selectedRunKey = EligibleRunKeys[0];
            OnChange(nameof(SelectedRunKey));
            RunKeyHint = UiText.Fmt(
                "Patch.Ncl.RunKeySingle",
                candidates.Count);
        }
        else
        {
            RunKeyHint = UiText.Fmt(
                "Patch.Ncl.RunKeyMultiple",
                EligibleRunKeys.Count);
        }

        RefreshCommands();
    }

    private async Task PreviewConversion()
    {
        if (SelectedCheat is null ||
            _version is null)
        {
            return;
        }

        if (!OptionSelectors.All(item => item.HasSelection))
        {
            PreviewStatus = UiText.GetText(
                "Patch.Ncl.Reason.OptionSelectionRequired");
            return;
        }

        if (SelectedRunKey is null)
        {
            PreviewStatus = UiText.GetText(
                EligibleRunKeys.Count == 0
                    ? "Patch.Ncl.RunKeyNoneEligible"
                    : "Patch.Ncl.Reason.PpuSelectionRequired");
            return;
        }

        if (!CanPreview())
        {
            return;
        }

        InvalidatePreview();

        var target = new NclPpuConversionTarget(
            SelectedRunKey,
            SelectedCheat.Name,
            _gameTitle,
            _game.Serial,
            _version,
            SelectedCheat.Author,
            SelectedCheat.Notes);

        var selectedCheat = SelectedCheat;
        var dialect = SelectedDialect?.Value;
        var path = FilePath;
        var sourceSha256 = _inspection?.SourceSha256;
        var bundled = !IsExternalSource ? selectedCheat.BundledCandidate : null;
        var optionSelection = BuildOptionSelection();

        // A cheat that declares referenced placeholders may only be converted
        // with a complete explicit selection.
        if (selectedCheat.RequiresOptionSelection &&
            optionSelection is null)
        {
            PreviewStatus = UiText.GetText(
                "Patch.Ncl.Reason.OptionSelectionRequired");
            RefreshCommands();
            return;
        }

        var logPath = LogPath;
        var binding = await CaptureEvidenceBindingAsync(logPath);
        if (binding is null)
        {
            PreviewStatus = UiText.GetText("Patch.Ncl.EvidenceChanged");
            RefreshCommands();
            return;
        }

        NclManagedPatchPreview? preview;
        try
        {
            await ProbeRace("acquired");
            preview = await Task.Run(() =>
            {
                if (bundled is not null)
                {
                    return _flow.PrepareBundledNclManagedPatch(
                        new NclBundledManagedPatchRequest(
                            bundled,
                            logPath,
                            target,
                            optionSelection),
                        _install,
                        _enabledMatches);
                }

                if (dialect is null || string.IsNullOrWhiteSpace(sourceSha256))
                {
                    return null;
                }

                return _flow.PrepareNclManagedPatch(
                    new NclPpuConversionFileRequest(
                        path,
                        logPath,
                        dialect.Value,
                        selectedCheat.Index,
                        target,
                        sourceSha256,
                        optionSelection),
                    _install,
                    _enabledMatches);
            });
            await ProbeRace("published");
        }
        catch (Exception)
        {
            Details = string.Empty;
            PreviewStatus =
                UiText.GetText("Patch.Ncl.PreviewFailed");
            RefreshCommands();
            return;
        }

        // Revalidated at publication: a preview of a boot, game version or log
        // that changed while it was prepared, or that was read from another boot
        // than the bound one, is discarded, never shown as ready.
        if ((preview?.Conversion is { IsOk: true } converted &&
             !OriginMatches(binding, converted.EvidenceOrigin)) ||
            !await IsEvidenceCurrentAsync(binding))
        {
            InvalidatePreview();
            PreviewStatus = UiText.GetText("Patch.Ncl.EvidenceChanged");
            return;
        }

        _preview = preview;
        _previewBinding = binding;
        Details = PreviewDetails(preview);

        if (preview is null || !preview.IsOk ||
            preview.Code != NclManagedPatchPreviewCode.Success ||
            preview.Conversion is null ||
            preview.ManagedPreparation is null)
        {
            PreviewStatus = PreviewReason(preview);
            RefreshCommands();
            return;
        }

        PreviewStatus = UiText.Fmt(
            "Patch.Ncl.PreviewReady",
            preview.Conversion.VerifiedByteCount,
            preview.Conversion.InstructionCount) +
            LegacyArtemisNotice(preview.Conversion.LegacyArtemisFindings);

        OnChange(nameof(HasPreview));
        RefreshCommands();
    }

    private async Task Apply()
    {
        if (!HasPreview ||
            _preview is null ||
            SelectedCheat is null ||
            string.IsNullOrWhiteSpace(_version))
        {
            return;
        }

        try
        {
            if (_isRpcs3Running())
            {
                ResMsg =
                    UiText.GetText("Patch.Ncl.Rpcs3Running");
                return;
            }

            // The preview must still describe the current evidence, both when
            // Apply is requested and after the user confirms it.
            if (!await IsEvidenceCurrentAsync(_previewBinding))
            {
                InvalidatePreview();
                ResMsg = UiText.GetText("Patch.Ncl.EvidenceChanged");
                return;
            }

            var verifiedBytes =
                _preview.Conversion?.VerifiedByteCount ?? 0;

            if (!_confirm(
                    UiText.Fmt(
                        "Patch.Ncl.ApplyConfirm",
                        SelectedCheat.Name,
                        _game.Serial,
                        _version,
                        verifiedBytes),
                    UiText.GetText("Patch.Ncl.Title")))
            {
                return;
            }

            if (_preview is null ||
                !await IsEvidenceCurrentAsync(_previewBinding))
            {
                InvalidatePreview();
                ResMsg = UiText.GetText("Patch.Ncl.EvidenceChanged");
                return;
            }

            var prepared = _preview;
            var result = await Task.Run(() => _flow.ApplyNclManagedPatch(
                prepared,
                _install));

            _applied = true;
            ResMsg = UiText.Fmt(
                "Patch.Ncl.ApplySuccess",
                result.ChgList.Count);

            RefreshCommands();
        }
        catch (Exception)
        {
            Details = string.Empty;
            ResMsg =
                UiText.GetText("Patch.Ncl.ApplyFailed");
        }
    }

    // Secondary diagnostic surface for PPU eligibility: one canonical line per
    // candidate executable, naming the evidence and binding stage that decided
    // it. This is what distinguishes "not logged" from "does not cover".
    private static string RunKeyDetails(
        NclRunKeyEligibilityResult eligibility)
    {
        return string.Join(
            Environment.NewLine,
            eligibility.Candidates.Select(item =>
                item.BindingCode is { } bindingCode
                    ? $"{item.RunKey}: {item.EvidenceCode}/{bindingCode}"
                    : $"{item.RunKey}: {item.EvidenceCode}"));
    }

    // Canonical internal state stays in Details, which is the existing
    // secondary diagnostic surface. What a normal user reads is a localized
    // reason derived from the stage that actually failed, so distinct causes
    // never collapse into one message and the real reason is never hidden.
    private static string PreviewReason(
        NclManagedPatchPreview? preview)
    {
        if (preview is null)
        {
            return UiText.GetText("Patch.Ncl.Reason.Unknown");
        }

        var conversion = preview.Conversion;
        if (conversion is not null &&
            conversion.Code != NclPpuConversionCode.Success)
        {
            return conversion.Code switch
            {
                NclPpuConversionCode.EvidenceRejected =>
                    UiText.GetText("Patch.Ncl.Reason.PpuEvidenceMissing"),

                NclPpuConversionCode.BindingRejected =>
                    conversion.BindingCode switch
                    {
                        NclAddressBindCode.UnmappedWrite or
                        NclAddressBindCode.CrossesDomainBoundary =>
                            UiText.GetText("Patch.Ncl.Reason.PpuAddressMismatch"),

                        NclAddressBindCode.NoDomains =>
                            UiText.GetText("Patch.Ncl.Reason.PpuEvidenceMissing"),

                        _ =>
                            UiText.GetText("Patch.Ncl.Reason.BindingRejected")
                    },

                NclPpuConversionCode.LoweringRejected =>
                    UiText.GetText("Patch.Ncl.Reason.NotStatic"),

                NclPpuConversionCode.ParseRejected =>
                    UiText.GetText("Patch.Ncl.Reason.SourceRejected"),

                NclPpuConversionCode.VerificationMismatch =>
                    UiText.GetText("Patch.Ncl.Reason.VerificationRejected"),

                NclPpuConversionCode.EmissionRejected =>
                    UiText.GetText("Patch.Ncl.Reason.EmissionRejected"),

                NclPpuConversionCode.InvalidRequest or
                NclPpuConversionCode.CheatSelectionOutOfRange =>
                    UiText.GetText("Patch.Ncl.Reason.SelectionInvalid"),

                _ =>
                    UiText.GetText("Patch.Ncl.Reason.Unknown")
            };
        }

        return preview.Code switch
        {
            NclManagedPatchPreviewCode.ConversionRejected =>
                UiText.GetText("Patch.Ncl.Reason.SourceRejected"),

            NclManagedPatchPreviewCode.GeneratedPatchRejected =>
                UiText.GetText("Patch.Ncl.Reason.PatchRejected"),

            NclManagedPatchPreviewCode.PlanRejected =>
                UiText.GetText("Patch.Ncl.Reason.PlanRejected"),

            NclManagedPatchPreviewCode.AlreadyInManagedFile =>
                UiText.GetText("Patch.Ncl.Reason.AlreadyInManagedFile"),

            NclManagedPatchPreviewCode.ManagedPreparationRejected =>
                UiText.GetText("Patch.Ncl.Reason.PreparationRejected"),

            _ =>
                UiText.GetText("Patch.Ncl.Reason.Unknown")
        };
    }

    private static string PreviewDetails(NclManagedPatchPreview? preview)
    {
        if (preview is null)
        {
            return string.Empty;
        }

        var lines = new List<string>
        {
            $"Preview: {preview.Code}"
        };
        var conversion = preview.Conversion;
        if (conversion is not null)
        {
            lines.Add($"Conversion: {conversion.Code}");

            if (conversion.EvidenceCode is { } evidenceCode)
            {
                lines.Add($"Evidence: {evidenceCode}");
            }

            if (conversion.BindingCode is { } bindingCode)
            {
                lines.Add($"Binding: {bindingCode}");
            }

            if (conversion.EmissionCode is { } emissionCode)
            {
                lines.Add($"Emission: {emissionCode}");
            }

            if (!string.IsNullOrWhiteSpace(conversion.RunKey))
            {
                lines.Add($"Run key: {conversion.RunKey}");
            }

            lines.Add($"Verified bytes: {conversion.VerifiedByteCount}");
            lines.Add($"Instructions: {conversion.InstructionCount}");
            lines.AddRange(conversion.LegacyArtemisFindings.Select(item =>
                item.Kind is NclArtemisLegacyKind.ValueDiffers or
                    NclArtemisLegacyKind.AddressDiffers or
                    NclArtemisLegacyKind.AddressTokenLength
                    ? $"Legacy Artemis: {item.Kind} line {item.Line}: R3Config {item.R3Config}, Artemis PRX {item.LegacyArtemis}"
                    : $"Legacy Artemis: {item.Kind} line {item.Line}"));
        }

        return string.Join(
            Environment.NewLine,
            lines);
    }

    // D7: a minimal notice under the Preview result when legacy Artemis would
    // run the converted lines differently. The patch itself is unchanged.
    private static string LegacyArtemisNotice(
        IReadOnlyList<NclArtemisLegacyFinding> findings)
    {
        var notices = new List<string>();
        AddLegacyNotice(notices, findings, "Patch.Ncl.Legacy.LineDropped", NclArtemisLegacyKind.LineDropped);
        AddLegacyNotice(
            notices,
            findings,
            "Patch.Ncl.Legacy.Decode",
            NclArtemisLegacyKind.ValueDiffers,
            NclArtemisLegacyKind.AddressDiffers,
            NclArtemisLegacyKind.AddressTokenLength);
        AddLegacyNotice(notices, findings, "Patch.Ncl.Legacy.LineBuffer", NclArtemisLegacyKind.LineBufferOverflow);
        AddLegacyNotice(notices, findings, "Patch.Ncl.Legacy.NotDetermined", NclArtemisLegacyKind.NotDetermined);
        return notices.Count == 0
            ? string.Empty
            : Environment.NewLine + string.Join(Environment.NewLine, notices);
    }

    private static void AddLegacyNotice(
        List<string> notices,
        IReadOnlyList<NclArtemisLegacyFinding> findings,
        string key,
        params NclArtemisLegacyKind[] kinds)
    {
        var count = findings
            .Where(item => kinds.Contains(item.Kind))
            .Select(item => item.Line)
            .Distinct()
            .Count();
        if (count > 0)
        {
            notices.Add(UiText.Fmt(key, count));
        }
    }

    private bool CanPreview()
    {
        var runKey = SelectedRunKey;

        return !_applied &&
               !_gameMissing &&
               IsSourceReady &&
               SelectedCheat is not null &&
               OptionSelectors.All(item => item.HasSelection) &&
               runKey is not null &&
               EligibleRunKeys.Contains(
                   runKey,
                   StringComparer.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(_version) &&
               File.Exists(LogPath);
    }

    private void InvalidatePreview()
    {
        _preview = null;
        _previewBinding = null;
        PreviewStatus = string.Empty;
        Details = string.Empty;
        OnChange(nameof(HasPreview));
        RefreshCommands();
    }

    private void RefreshPrerequisites()
    {
        if (string.IsNullOrWhiteSpace(_version))
        {
            InspectionStatus =
                UiText.GetText("Patch.Ncl.NoVersion");
        }
        else
        {
            InspectionStatus = string.Empty;
        }

        // No PPU key is chosen before there is a resolved cheat to measure it
        // against. Which executables are eligible is address-domain evidence,
        // and RecomputeRunKeys is the only thing that decides it.
        ClearRunKeyEligibility();

        if (RunKeys.Count == 0)
        {
            RunKeyHint = NoRunKeyHint();
        }
        else if (!File.Exists(LogPath))
        {
            RunKeyHint = UiText.GetText("Patch.Ncl.LogMissing");
        }

        RefreshCommands();
    }

    private void RefreshCommands()
    {
        // The PPU stage is derived state, so it is republished from the same
        // place the commands re-evaluate rather than from a separate flag.
        OnChange(nameof(RequiresPpuRunKey));
        PickCmd.RaiseCan();
        CloseCmd.RaiseCan();
        _inspectCmd.RaiseCan();
        _runKeysCmd.RaiseCan();
        UseBundledCmd.RaiseCan();
        PreviewCmd.RaiseCan();
        ApplyCmd.RaiseCan();
        UpdateEvidenceState();
    }

    // ---- RPCS3 evidence (launch / fingerprint / refresh) -------------------
    // The dialog only forwards the main window's existing commands. Whether
    // evidence can matter is decided here from the discovered cheat status:
    // discovery, convertibility and apply eligibility stay separate questions.

    public RelayCmd EvidenceLaunchCmd { get; }

    public RelayCmd EvidenceCaptureCmd { get; }

    public RelayCmd EvidenceRefreshCmd { get; }

    public bool HasEvidenceHost => _host is not null && !_detached;

    // The host's commands act on its selected game: only while that is exactly
    // this dialog's game, and nothing here is running or already applied.
    private bool EvidenceActionable =>
        HasEvidenceHost &&
        !_applied &&
        !_isBusy &&
        !_gameMissing &&
        !HostBusy &&
        _host!.IsBoundTo(_game.Serial, _game.Version);

    public bool ShowEvidenceRow =>
        HasEvidenceHost &&
        (_gameMissing || _hasMatchingDefinitions);

    // Launch follows only the existence of definitions that match this exact
    // game and version in the active source. Never CanConvert, never the
    // fingerprint, never the session: launching is not conversion.
    public bool ShowEvidenceLaunch =>
        _hasMatchingDefinitions && !_gameMissing && _host is { ShowLaunch: true };

    // Capture has its own reason: a statically convertible cheat is waiting
    // for a game that has no fingerprint at all.
    public bool ShowEvidenceCapture =>
        _evidenceNeeded && !_gameMissing && _host is { ShowCapture: true };

    public bool ShowEvidenceRefresh =>
        _hasMatchingDefinitions && !_gameMissing && _host is { ShowRefresh: true };

    public string EvidenceHint
    {
        get
        {
            if (_gameMissing)
            {
                return UiText.GetText("Patch.Ncl.Evidence.GameMissing");
            }

            if (_evidenceCannotHelp)
            {
                return UiText.GetText("Patch.Ncl.Evidence.CannotHelp");
            }

            // The dialog's own live reading speaks for a running game; the host's
            // launch hint is about closing RPCS3 for a later re-analysis.
            if (_liveStatus.Length > 0)
            {
                return _liveStatus;
            }

            var hostHint = _host?.Hint;
            if (!_evidenceNeeded)
            {
                return hostHint ?? string.Empty;
            }

            return string.IsNullOrWhiteSpace(hostHint)
                ? UiText.GetText("Patch.Ncl.Evidence.Needed")
                : hostHint;
        }
    }

    public string EvidenceStatus =>
        _evidenceNeeded
            ? _host?.CaptureStatus ?? string.Empty
            : string.Empty;

    // Evidence is only useful for a cheat that is statically convertible and
    // still lacks a usable game/session. A cheat that needs runtime values is
    // never helped by a fingerprint or a session, and says so instead.
    private void UpdateEvidenceState()
    {
        if (_host is null || _detached || _isBusy)
        {
            return;
        }

        var cheat = SelectedCheat;
        var convertible = cheat is null
            ? Cheats.Any(item => item.CanConvert)
            : IsSourceReady && cheat.CanConvert;
        var noEligibleKey = EligibleRunKeys.Count == 0;
        var needed = convertible &&
                     noEligibleKey &&
                     (cheat is null
                         ? RunKeys.Count == 0 || !File.Exists(LogPath)
                         : RunKeys.Count == 0 ||
                           !File.Exists(LogPath) ||
                           _sessionMissing);
        var cannotHelp = cheat is { CanConvert: false };

        // Definitions the active source lists for this game, in the original
        // discovery tiers: exact version and same-serial other version alike.
        // Launching is not conversion: a mismatching-version definition shows
        // the control too, while CanConvert/Preview/Apply stay blocked for it.
        var matching = Cheats.Any(item => IsExecutableDefinition(item.Status));

        var changed = needed != _evidenceNeeded ||
                      cannotHelp != _evidenceCannotHelp ||
                      matching != _hasMatchingDefinitions;
        _evidenceNeeded = needed;
        _evidenceCannotHelp = cannotHelp;
        _hasMatchingDefinitions = matching;

        // Fingerprint acquisition is offered to a game without any hash only
        // while a statically convertible cheat is waiting for evidence.
        _host.SetEvidenceDemand(
            needed &&
            RunKeys.Count == 0 &&
            _game.HCanPpuList.Count == 0);

        if (changed)
        {
            RaiseEvidenceChanged();
        }
    }

    // Metadata alone (alternative names, PARAM.SFO blocks) and unparsable
    // entries are listed by discovery but are not cheats.
    internal static bool IsExecutableDefinition(NclVerifyStat status) =>
        status is NclVerifyStat.OfflineStaticCandidate or
            NclVerifyStat.OptionSelectionRequired or
            NclVerifyStat.RuntimeEvidenceRequired or
            NclVerifyStat.ConstantRuntimeRequired or
            NclVerifyStat.Unsupported;

    // ---- live evidence (RPCS3 running) -------------------------------------
    // Identity discovery only: the running game's serial, APP_VER and executable
    // hash from RPCS3.log. Address evidence and run-key eligibility are still
    // measured by the existing collector, and Apply stays blocked while RPCS3
    // runs. A log fingerprint never resolves pointer chains or runtime values.

    public string LiveStatus => _liveStatus;

    internal Task LiveLoop => _live?.Loop ?? Task.CompletedTask;

    private void RefreshEvidence()
    {
        if (_host is null || _detached)
        {
            return;
        }

        bool running;
        try
        {
            running = _host.QueryRunning().Running;
        }
        catch (Exception ex)
        {
            // Whether RPCS3 runs is unknown: neither reading is started.
            OnLiveFault(ex);
            return;
        }

        if (running)
        {
            _evidenceGeneration++;
            _liveMeasuredOffset = -1;
            _live?.Restart();
            return;
        }

        _host.RefreshCmd.Execute(null);
    }

    internal Exception? LiveFault => _live?.LastFault;

    // A reading failed unexpectedly. What it last proved is withdrawn before
    // the failure is shown: raising the generation alone already makes every
    // bound eligibility and preview stale, whatever happens after it.
    private void OnLiveFault(Exception fault)
    {
        if (_detached)
        {
            return;
        }

        _evidenceGeneration++;
        _liveSessionId = null;
        _liveBinding = null;
        _liveMeasuredOffset = -1;
        _recomputePending = false;
        RunKeys = [];
        OnChange(nameof(RunKeys));
        ClearRunKeyEligibility();
        InvalidatePreview();
        SetLiveStatus(UiText.Fmt("Patch.Ncl.Live.ReadError", fault.Message));
    }

    private bool OnLiveTick(NclLiveTick tick)
    {
        if (_detached)
        {
            return false;
        }

        var snapshot = tick.Snapshot;
        // Keep evidence from the final process-exit read for the offline
        // workflow. A stopped boot is never evidence of a still-running game.
        var sessionId = snapshot.State == NclLiveSessionState.Verified &&
                        (!snapshot.SessionStopped || tick.Ended) &&
                        !tick.TimedOut
            ? snapshot.SessionId
            : null;
        var changed = sessionId != _liveSessionId;
        if (changed || (sessionId is null && tick.Running && RunKeys.Count != 0))
        {
            _evidenceGeneration++;
            _liveBinding = sessionId is null ? null : BindLive(tick);
            _liveSessionId = sessionId;
            RunKeys = sessionId is null
                ? []
                : BuildPpuRunKeys(_game with { AuthPpu = [snapshot.PpuHashes[0]] });
            OnChange(nameof(RunKeys));
            ClearRunKeyEligibility();
            InvalidatePreview();
            RefreshCommands();
        }

        if (sessionId is not null &&
            (changed || (_sessionMissing && snapshot.Offset != _liveMeasuredOffset)))
        {
            _liveMeasuredOffset = snapshot.Offset;
            _recomputePending = _initialized;
            RunPendingRecompute();
        }

        SetLiveStatus(LiveMessage(tick));
        return true;
    }

    // ---- evidence binding ----------------------------------------------------
    // The live monitor pauses while the dialog is busy, so a reboot, a version
    // change or a new RPCS3 process during an in-flight measurement would only
    // be seen on the next tick. Every eligibility and preview result is
    // therefore bound to the evidence it was taken from and revalidated by an
    // independent read before it is published and before Apply.

    // Test seam: awaited at "acquired" (binding taken, evidence not yet read)
    // and "published" (evidence read, not yet revalidated).
    internal Func<string, Task>? RaceProbe { get; set; }

    private Task ProbeRace(string stage) =>
        RaceProbe?.Invoke(stage) ?? Task.CompletedTask;

    private static NclLiveBinding? BindLive(NclLiveTick tick)
    {
        var snapshot = tick.Snapshot;
        var emulator = tick.Process;
        if (emulator.StartedUtc is not { } started ||
            snapshot.BootOffset is not { } boot ||
            string.IsNullOrEmpty(snapshot.BootPrefixSha256) ||
            string.IsNullOrEmpty(snapshot.BootRecordSha256) ||
            string.IsNullOrEmpty(snapshot.Serial) ||
            string.IsNullOrEmpty(snapshot.AppVersion) ||
            snapshot.PpuHashes.Count == 0)
        {
            return null;
        }

        return new NclLiveBinding(
            emulator.ProcessId,
            started,
            boot,
            snapshot.BootPrefixSha256,
            snapshot.BootRecordSha256,
            snapshot.Serial,
            snapshot.AppVersion,
            snapshot.PpuHashes[0]);
    }

    // Null when the evidence cannot be bound: a live session whose boot is not
    // fully identified, or a log that cannot be identified, fails closed.
    private async Task<NclEvidenceBinding?> CaptureEvidenceBindingAsync(string logPath)
    {
        var generation = _evidenceGeneration;
        if (_liveSessionId is not null)
        {
            return _liveBinding is { } live
                ? new NclEvidenceBinding(generation, logPath, live, -1, default)
                : null;
        }

        try
        {
            var info = new FileInfo(logPath);
            return info.Exists
                ? new NclEvidenceBinding(
                    generation,
                    logPath,
                    null,
                    info.Length,
                    info.LastWriteTimeUtc,
                    await Task.Run(() => NclPpuAddressDomainEvidenceCollector.HashLog(logPath)))
                : null;
        }
        catch (Exception ex) when (
            ex is IOException or
            UnauthorizedAccessException or
            ArgumentException or
            NotSupportedException)
        {
            return null;
        }
    }

    // Whether the evidence really was read from the bound boot (live) or the
    // bound log content (offline), as the collector itself reports.
    private static bool OriginMatches(
        NclEvidenceBinding binding,
        NclPpuEvidenceOrigin? origin)
    {
        var (expected, actual) = binding.Live is { } live
            ? (live.BootRecordSha256, origin?.BootRecordSha256)
            : (binding.LogSha256, origin?.LogSha256);
        return expected is not null &&
               string.Equals(expected, actual, StringComparison.Ordinal);
    }

    // True only when nothing the result was measured against has changed:
    // the dialog observed no evidence change, the same log is preferred, and
    // an independent read still finds the bound boot (live) or the identical
    // log (offline). Never throws; any failure is "not current".
    private async Task<bool> IsEvidenceCurrentAsync(NclEvidenceBinding? binding)
    {
        if (binding is null ||
            _detached ||
            binding.Generation != _evidenceGeneration)
        {
            return false;
        }

        bool current;
        try
        {
            if (!string.Equals(
                    binding.LogPath,
                    LogPath,
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var run = _host?.QueryRunning() ?? new NclRunningState(false, null);
            if (binding.Live is { } live)
            {
                if (run.Running &&
                    (run.StartedUtc != live.StartedUtc ||
                     run.ProcessId != live.ProcessId))
                {
                    return false;
                }

                var path = binding.LogPath;
                var serial = _game.Serial;
                var version = _version;
                var snapshot = await Task.Run(() =>
                    new NclLiveSessionReader(path, serial, version, live.StartedUtc).Update());
                current = snapshot.State == NclLiveSessionState.Verified &&
                          (!run.Running || !snapshot.SessionStopped) &&
                          snapshot.BootOffset == live.BootOffset &&
                          string.Equals(
                              snapshot.BootPrefixSha256,
                              live.BootPrefixSha256,
                              StringComparison.Ordinal) &&
                          string.Equals(
                              snapshot.BootRecordSha256,
                              live.BootRecordSha256,
                              StringComparison.Ordinal) &&
                          string.Equals(
                              snapshot.Serial,
                              live.Serial,
                              StringComparison.OrdinalIgnoreCase) &&
                          PatVer.Equals(snapshot.AppVersion, live.AppVersion) &&
                          snapshot.PpuHashes.Count > 0 &&
                          string.Equals(
                              snapshot.PpuHashes[0],
                              live.PpuHash,
                              StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                // An offline result is not current once RPCS3 runs again or
                // the log was written after it was measured. Size and time are
                // the cheap check; the content decides, because a replaced log
                // can keep both.
                var info = new FileInfo(binding.LogPath);
                current = !run.Running &&
                          info.Exists &&
                          info.Length == binding.LogLength &&
                          info.LastWriteTimeUtc == binding.LogWriteUtc &&
                          string.Equals(
                              await Task.Run(() =>
                                  NclPpuAddressDomainEvidenceCollector.HashLog(binding.LogPath)),
                              binding.LogSha256,
                              StringComparison.Ordinal);
            }
        }
        catch (Exception)
        {
            return false;
        }

        // Re-checked after the read: an event handled meanwhile wins.
        return current &&
               !_detached &&
               binding.Generation == _evidenceGeneration;
    }

    private string LiveMessage(NclLiveTick tick)
    {
        var snapshot = tick.Snapshot;
        if (tick.Ended)
        {
            return UiText.GetText("Patch.Ncl.Live.Ended");
        }

        if (snapshot.SessionStopped && !tick.TimedOut)
        {
            return UiText.GetText("Patch.Ncl.Live.Waiting");
        }

        return snapshot.State switch
        {
            NclLiveSessionState.Verified when _sessionMissing || tick.TimedOut =>
                UiText.GetText("Patch.Ncl.Live.Insufficient"),
            NclLiveSessionState.Verified =>
                UiText.Fmt(
                    "Patch.Ncl.Live.Verified",
                    snapshot.Serial ?? string.Empty,
                    snapshot.AppVersion ?? string.Empty),
            NclLiveSessionState.AwaitingHash =>
                UiText.GetText("Patch.Ncl.Live.Reading"),
            NclLiveSessionState.WrongGame =>
                UiText.Fmt(
                    "Patch.Ncl.Live.WrongGame",
                    snapshot.Serial ?? string.Empty,
                    _game.Serial),
            NclLiveSessionState.WrongVersion =>
                UiText.Fmt(
                    "Patch.Ncl.Live.WrongVersion",
                    snapshot.AppVersion ?? string.Empty,
                    _version ?? string.Empty),
            NclLiveSessionState.UnboundProcess =>
                UiText.GetText("Patch.Ncl.Live.UnboundProcess"),
            NclLiveSessionState.Error =>
                UiText.Fmt(
                    "Patch.Ncl.Live.ReadError",
                    snapshot.Error ?? string.Empty),
            _ when tick.TimedOut =>
                UiText.GetText("Patch.Ncl.Live.Insufficient"),
            _ => UiText.GetText("Patch.Ncl.Live.Waiting")
        };
    }

    private void SetLiveStatus(string value)
    {
        if (_liveStatus == value)
        {
            return;
        }

        _liveStatus = value;
        OnChange(nameof(LiveStatus));
        OnChange(nameof(EvidenceHint));
    }

    private void RaiseEvidenceChanged()
    {
        OnChange(nameof(ShowEvidenceRow));
        OnChange(nameof(ShowEvidenceLaunch));
        OnChange(nameof(ShowEvidenceCapture));
        OnChange(nameof(ShowEvidenceRefresh));
        OnChange(nameof(EvidenceHint));
        OnChange(nameof(EvidenceStatus));
        EvidenceLaunchCmd.RaiseCan();
        EvidenceCaptureCmd.RaiseCan();
        EvidenceRefreshCmd.RaiseCan();
    }

    private void OnHostStateChanged(object? sender, EventArgs e)
    {
        if (_detached)
        {
            return;
        }

        // RPCS3 starting or stopping changes which session the log belongs to:
        // a preview prepared before that no longer matches the evidence.
        var running = _host!.IsRpcs3Running;
        if (running != _hostWasRunning)
        {
            _hostWasRunning = running;
            _evidenceGeneration++;
            InvalidatePreview();
            if (running)
            {
                _liveSessionId = null;
                _liveBinding = null;
                RunKeys = [];
                OnChange(nameof(RunKeys));
                ClearRunKeyEligibility();
                SetLiveStatus(string.Empty);
            }
        }

        if (running)
        {
            _live?.Start();
        }

        OnChange(nameof(IsBusy));
        OnChange(nameof(CanEdit));
        RaiseEvidenceChanged();
        PickCmd.RaiseCan();
        CloseCmd.RaiseCan();
        _inspectCmd.RaiseCan();
        _runKeysCmd.RaiseCan();
        UseBundledCmd.RaiseCan();
        PreviewCmd.RaiseCan();
        ApplyCmd.RaiseCan();
        RunPendingRecompute();
    }

    // The main window finished an analysis: the game list was rebuilt, so the
    // descriptor held here may be stale. Re-resolve by exact serial + version;
    // a missing or ambiguous game blocks Preview/Apply instead of guessing.
    private void OnHostEvidenceRefreshed(object? sender, EventArgs e)
    {
        if (_detached || _applied)
        {
            return;
        }

        var current = _host!.FindGame(_game.Serial, _game.Version);
        _evidenceGeneration++;
        InvalidatePreview();
        if (current is null)
        {
            _gameMissing = true;
            ClearRunKeyEligibility();
            RunKeyHint = UiText.GetText("Patch.Ncl.Evidence.GameMissing");
            RaiseEvidenceChanged();
            RefreshCommands();
            return;
        }

        _gameMissing = false;
        _game = current;
        if (!_host.IsRpcs3Running)
        {
            _liveSessionId = null;
            _liveBinding = null;
            RunKeys = BuildPpuRunKeys(current);
        }
        OnChange(nameof(RunKeys));
        OnChange(nameof(GameIdentity));

        // Measured again as soon as the dialog is editable: the main window may
        // still be finishing the capture that triggered this analysis.
        _recomputePending = _initialized;
        RefreshCommands();
        RunPendingRecompute();
    }

    private void RunPendingRecompute()
    {
        if (!_recomputePending || !CanEdit)
        {
            return;
        }

        _recomputePending = false;
        _runKeysCmd.Execute(null);
    }

    private static string InspectionError(
        NclManagedPatchInspectionCode code)
    {
        return code switch
        {
            NclManagedPatchInspectionCode.SourceSerialMismatch or
            NclManagedPatchInspectionCode.SourceVersionMismatch =>
                UiText.GetText("Patch.Ncl.IdentityMismatch"),

            NclManagedPatchInspectionCode.NoStaticCandidates =>
                UiText.GetText("Patch.Ncl.NoStatic"),

            _ =>
                UiText.GetText("Patch.Ncl.ParseFailed")
        };
    }

    internal static bool IsSessionEvidenceMissing(
        IReadOnlyList<NclRunKeyCandidate> candidates)
    {
        return candidates.Count > 0 &&
               candidates.All(item =>
                   !item.IsEligible &&
                   item.EvidenceCode is
                       NclPpuDomainEvidenceCode.SessionNotFound or
                       NclPpuDomainEvidenceCode.HashNotFound);
    }

    // No authoritative hash: a captured fingerprint alone is never a run key
    // (it carries no PT_LOAD evidence), so say what is really missing.
    private string NoRunKeyHint()
    {
        return _game.HCanPpuList.Count > 0
            ? UiText.GetText("Patch.Ncl.NoSession")
            : UiText.GetText("Patch.Ncl.NoPpu");
    }

    private static string[] BuildPpuRunKeys(
        Rpcs3GameDescriptor game)
    {
        return
        [
            .. game.PpuList
                .Select(hash =>
                {
                    if (!RunKey.TryNorm2(
                            HashKind.Ppu,
                            hash,
                            out var normalized))
                    {
                        return null;
                    }

                    return string.Concat(
                        "PPU-",
                        normalized);
                })
                .Where(runKey =>
                    !string.IsNullOrWhiteSpace(runKey))
                .Select(runKey => runKey!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(
                    runKey => runKey,
                    StringComparer.OrdinalIgnoreCase)
        ];
    }
}
