using System.Globalization;
using R3Config.Lang;
using R3Config.Svc.Discovery;

namespace R3Config.Vm;

// R3-B to R3-D inside the window. When one address is left the program finds
// the pointer to it, reads the game's code once, ranks the stores that write
// the value and drafts a patch from the leading one. Everything is read only:
// the draft is shown with its original bytes and is never written to RPCS3,
// applied or enabled. Trying it in the game is a separate, later step.
internal sealed partial class CheatDiscoveryVm
{
    private const int MaxTargets = 4;
    private const int ShownPerTarget = 20;
    private PpuCodeImage? _image;
    private GuestSessionMark? _imageMark;
    private InstructionRow? _instruction;
    private bool _sawDown;
    private bool _sawUp;
    private byte[]? _lastExact;
    private string _analysis = string.Empty;
    private string _draft = string.Empty;
    private string _draftStatus = string.Empty;

    public sealed record InstructionRow(PpuStoreCandidate Candidate, string Display)
    {
        public override string ToString() => Display;
    }

    public AsyncCmd AnalyzeCmd { get; private set; } = null!;

    public InstructionRow[] Instructions { get; private set; } = [];

    public string AnalysisStatus { get => _analysis; private set => Set(ref _analysis, value); }

    public string DraftText { get => _draft; private set => Set(ref _draft, value); }

    public string DraftStatus { get => _draftStatus; private set => Set(ref _draftStatus, value); }

    public InstructionRow? SelectedInstruction
    {
        get => _instruction;
        set
        {
            if (Set(ref _instruction, value))
            {
                OnChange(nameof(InstructionDetail));
            }
        }
    }

    // Why the selected store is where it is in the list, in words.
    public string InstructionDetail => SelectedInstruction is { } row
        ? string.Join(Get("Reason.Separator"), row.Candidate.Reasons.Select(reason => Get("Reason." + reason)))
        : string.Empty;

    private void CreateAnalysis() => AnalyzeCmd = new AsyncCmd(() => Operation = AnalyzeAsync(), CanAnalyze);

    private bool CanAnalyze() =>
        CanStart() && _step is not null && Selected is not null && _source.Code.Count > 0 &&
        _step.Result.Format.Type != MemoryValueType.BytePattern;

    // What the user's own searches saw the value do.
    // Two exact numbers say it as well: 50 and later 47 is a value that fell.
    private void Saw(MemoryScanFormat format, MemoryScanFilter filter, bool first)
    {
        if (first)
        {
            _sawDown = _sawUp = false;
            _lastExact = null;
        }

        var exact = filter.Kind == MemoryScanKind.Exact && format.Type != MemoryValueType.BytePattern ? filter.Value.ToArray() : null;
        var moved = exact is not null && _lastExact is not null ? format.Compare(exact, _lastExact) : null;
        _sawDown |= filter.Kind == MemoryScanKind.Decreased || moved < 0;
        _sawUp |= filter.Kind == MemoryScanKind.Increased || moved > 0;
        _lastExact = exact ?? _lastExact;
    }

    private PpuValueChange Observed => _sawDown == _sawUp ? PpuValueChange.Unknown
        : _sawDown ? PpuValueChange.Decrease : PpuValueChange.Increase;

    // A scan that leaves one address goes on by itself.
    private async Task ScanThenAnalyzeAsync(bool first)
    {
        await ScanAsync(first);
        if (_trace is { Result.Count: 1 } && CanAnalyze())
        {
            await AnalyzeAsync();
        }
    }

    // The scan's own line (counts and time) stays; the analysis has its own.
    private Task AnalyzeAsync()
    {
        var shown = Status;
        return RunAsync(async (sweep, progress, token) =>
        {
            var step = _step!;
            var row = Selected!;
            var format = step.Result.Format;
            var floating = format.Type is MemoryValueType.SinglePrecision or MemoryValueType.DoublePrecision;
            var observed = Observed;
            var targets = new List<PpuStoreTarget>();
            var found = PointerSearch.Empty;
            var places = 0;
            var note = PointerChainNote.None;
            if (_source.StaticData.Any(range => row.Address >= range.Start && row.Address < range.End))
            {
                targets.Add(new PpuStoreTarget(format.Width, floating, null, row.Address, observed));
            }
            else
            {
                var known = KnownChains(step, out note);
                found = await sweep.FindPointersAsync(_source.PointerModule, row.Address, PointerWindows, PointerDepth, known, progress, Held, token);
                var offsets = Places(found).ToArray();
                places = offsets.Length;
                targets.AddRange(offsets.Take(MaxTargets)
                    .Select(offset => new PpuStoreTarget(format.Width, floating, offset, null, observed)));
            }

            var reuse = _image is not null && _imageMark is not null && sweep.Session.IsCurrent(_imageMark);
            var image = targets.Count == 0 ? null
                : reuse ? _image!
                : await PpuCodeReader.ReadAsync(sweep.Session, _source.Code, _source.PatchesApplied, token);
            var rankings = image is null ? Array.Empty<PpuStoreRanking>() : targets.Select(target => PpuStoreAnalysis.Rank(image, target, MaxWatched, token)).ToArray();
            return () =>
            {
                if (!ReferenceEquals(Selected, row) || !ReferenceEquals(_step, step) || !sweep.Session.IsCurrent(step.Mark))
                {
                    return;
                }

                if (image is not null)
                {
                    _image = image;
                    _imageMark = step.Mark;
                }

                note = Remember(step, found, note);
                ShowPointers(found);
                Publish(step, image, rankings, found, places, note);
                _watchTargets = [.. targets];
                VerifyStatus = string.Empty;
                Status = shown;
            };
        });
    }

    // Where the value lies in the objects that point to it, the most certain
    // first: chains that held in another boot, then the nearest chains, then
    // places that only other objects point to.
    private static IEnumerable<int> Places(PointerSearch found) =>
        found.Held.Count > 0 ? Nearest(found.Held)
        : found.Chains.Count > 0 ? Nearest(found.Chains)
        : found.Bases.Select(item => item.Offset);

    private static IEnumerable<int> Nearest(IReadOnlyList<GuestPointerChain> chains) =>
        chains.Select(chain => chain.Offsets[^1]).Distinct().OrderBy(offset => Math.Abs((long)offset));

    // Chains of other boots of the same executable. A boot never confirms itself.
    private IReadOnlyList<GuestPointerChain> KnownChains(GuestSweepStep step, out PointerChainNote note) =>
        _keep.Chains(step, out note).OfOtherBoots(step.Session);

    // earlier: what reading the saved chains has already reported.
    private PointerChainNote Remember(GuestSweepStep step, PointerSearch found, PointerChainNote earlier) =>
        found.Chains.Count + found.Held.Count > 0 && _keep.Remember(step, found) is not PointerChainNote.None and var note ? note : earlier;

    // What the list, the search or the saved chains leave out.
    private static string PointerLimits(PointerSearch found, PointerChainNote note) => string.Join(" ", new[]
    {
        All(found).Skip(DisplayLimit).Any() ? UiText.Fmt("Discovery.PointerResults.Shown", DisplayLimit) : string.Empty,
        found.Truncated ? Get("PointerResults.More") : string.Empty,
        note == PointerChainNote.None ? string.Empty : Get("Chains." + note)
    }.Where(part => part.Length > 0));

    // Chains that also held in an earlier boot come first.
    private static IEnumerable<GuestPointerChain> All(PointerSearch found) =>
        found.Held.Concat(found.Chains).DistinctBy(PointerChainBook.KeyOf);

    private void Publish(GuestSweepStep step, PpuCodeImage? image, PpuStoreRanking[] rankings, PointerSearch found, int places, PointerChainNote note)
    {
        _watchSet = [.. rankings.SelectMany(ranking => ranking.Candidates)
            .GroupBy(candidate => candidate.Address).Select(group => group.OrderByDescending(item => item.Score).First())
            .OrderByDescending(candidate => candidate.Score).ThenBy(candidate => candidate.Address).Take(MaxWatched)];
        _matched = rankings.Sum(ranking => ranking.Matched);
        Instructions = [.. rankings.SelectMany(ranking => ranking.Candidates.Take(ShownPerTarget))
            .GroupBy(candidate => candidate.Address).Select(group => group.OrderByDescending(item => item.Score).First())
            .OrderByDescending(candidate => candidate.Score).ThenBy(candidate => candidate.Address)
            .Take(DisplayLimit).Select(candidate => new InstructionRow(candidate, InstructionText(candidate)))];
        OnChange(nameof(Instructions));
        SelectedInstruction = Instructions.FirstOrDefault();
        // Without a fixed address or a pointer there is no slot to look for.
        var pointer = image is null ? Get("Analysis.NoPointer")
            : found.Held.Count > 0 ? UiText.Fmt("Discovery.Analysis.Confirmed", All(found).Count(), found.Held.Count)
            : found.Chains.Count > 0 ? UiText.Fmt("Discovery.Analysis.OneBoot", found.Chains.Count)
            : found.Bases.Count > 0 ? UiText.Fmt("Discovery.Analysis.NoRoot", found.Bases.Sum(item => item.References))
            : Get("Analysis.Static");
        var leaders = rankings.Where(ranking => ranking.Verdict == PpuRankingVerdict.Leading)
            .Select(ranking => ranking.Candidates[0]).DistinctBy(candidate => candidate.Address).ToArray();
        var matched = _matched;
        string verdict;
        DraftText = string.Empty;
        if (image is null)
        {
            verdict = string.Empty;
            DraftStatus = string.Empty;
        }
        else if (leaders.Length == 1)
        {
            verdict = UiText.Fmt("Discovery.Analysis.Leading", $"0x{leaders[0].Address:X8}", matched);
            var intent = Intent(leaders[0]);
            var made = PpuPatchDrafter.Draft(image, leaders[0], intent, DraftName(intent), step.Title);
            DraftText = made.Draft?.Yaml ?? string.Empty;
            DraftStatus = made.Draft is { } draft
                ? Get("Draft.Unverified") + (draft.MayBeShared ? " " + Get("Draft.MayBeShared") : string.Empty)
                : Get("Draft.Refused." + made.Refusal);
        }
        else
        {
            verdict = matched == 0 ? Get("Analysis.NoStore") : UiText.Fmt("Discovery.Analysis.Unknown", matched);
            DraftStatus = Get("Draft.None");
        }

        // What a limit left out is said, so a verdict is never read as complete.
        AnalysisStatus = string.Join(" ", new[]
        {
            pointer,
            image is not null && places > MaxTargets ? UiText.Fmt("Discovery.Analysis.Places", places, MaxTargets) : string.Empty,
            PointerLimits(found, note),
            verdict,
            image is { PatchesApplied: > 0 } ? Get("Analysis.Patched") : string.Empty
        }.Where(part => part.Length > 0));
    }

    private PpuDraftIntent Intent(PpuStoreCandidate candidate) =>
        Goal.Goal is DiscoveryGoal.Health or DiscoveryGoal.Ammo or DiscoveryGoal.Ability || candidate.Change != PpuValueChange.Increase
            ? PpuDraftIntent.KeepFromDecreasing
            : PpuDraftIntent.DoubleIncrease;

    // Patch names stay in English, as in RPCS3's own patch files.
    private string DraftName(PpuDraftIntent intent)
    {
        var what = Goal.Goal switch
        {
            DiscoveryGoal.Health => "Health",
            DiscoveryGoal.Ammo => "Ammunition",
            DiscoveryGoal.Money => "Money",
            DiscoveryGoal.Points => "Points",
            DiscoveryGoal.Experience => "Experience",
            DiscoveryGoal.Ability => "Ability",
            _ => "Value"
        };
        return intent == PpuDraftIntent.DoubleIncrease
            ? $"{what} gains doubled (R3Config draft)"
            : $"{what} does not decrease (R3Config draft)";
    }

    private void ClearAnalysis()
    {
        Instructions = [];
        OnChange(nameof(Instructions));
        SelectedInstruction = null;
        AnalysisStatus = string.Empty;
        DraftText = string.Empty;
        DraftStatus = string.Empty;
        _watchSet = [];
        _watchTargets = [];
        _matched = 0;
        VerifyStatus = string.Empty;
        VerifyCmd.RaiseCan();
    }

    // The code image belongs to its boot.
    private void ForgetCode()
    {
        _image = null;
        _imageMark = null;
    }

    private string PointerText(GuestPointerChain chain) =>
        $"0x{_source.PointerModule.Start + chain.RootOffset:X8} -> " + string.Join(" -> ", chain.Offsets.Select(offset => $"+0x{offset:X}"));

    private static string InstructionText(PpuStoreCandidate candidate)
    {
        var access = PpuDataFlow.Decode(candidate.Address, candidate.Word).Access;
        var name = (candidate.Word >> 26) switch
        {
            36 => "stw",
            37 => "stwu",
            38 => "stb",
            39 => "stbu",
            44 => "sth",
            45 => "sthu",
            52 => "stfs",
            53 => "stfsu",
            54 => "stfd",
            55 => "stfdu",
            31 => ((candidate.Word >> 1) & 0x3FF) switch
            {
                151 => "stwx",
                183 => "stwux",
                215 => "stbx",
                247 => "stbux",
                407 => "sthx",
                439 => "sthux",
                149 => "stdx",
                181 => "stdux",
                663 => "stfsx",
                695 => "stfsux",
                727 => "stfdx",
                759 => "stfdux",
                662 => "stwbrx",
                918 => "sthbrx",
                660 => "stdbrx",
                _ => "st?x"
            },
            _ => (candidate.Word & 3) == 1 ? "stdu" : "std"
        };
        var data = (access.FloatingPoint ? "f" : "r") + access.DataRegister.ToString(CultureInfo.InvariantCulture);
        if (access.IndexRegister >= 0)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"0x{candidate.Address:X8}   {name} {data},r{(candidate.Word >> 16) & 31},r{access.IndexRegister}   {candidate.Score}   {candidate.Source}");
        }

        var offset = access.Displacement < 0 ? $"-0x{-access.Displacement:X}" : $"0x{access.Displacement:X}";
        return string.Create(CultureInfo.InvariantCulture,
            $"0x{candidate.Address:X8}   {name} {data},{offset}(r{access.BaseRegister})   {candidate.Score}   {candidate.Source}");
    }
}
