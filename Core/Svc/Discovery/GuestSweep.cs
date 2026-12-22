using System.Buffers.Binary;

namespace R3Config.Svc.Discovery;

public enum GuestSweepPhase
{
    // The game allocated memory moments ago; the sweep waits for it to settle.
    Settling,
    Reading
}

// Bytes of the planned read that are done. Total is what is planned, so it is
// a measured share and not an estimate.
public sealed record GuestSweepProgress(GuestSweepPhase Phase, long Read, long Total);

// One finished scan over any amount of guest memory. Its values arrived over
// Batches snapshots, one after the other: they are not from one moment, even
// when every single snapshot is.
public sealed record GuestSweepStep(
    GuestGameKey Game,
    string Title,
    CheatProvenance Provenance,
    string Session,
    GuestSessionMark Mark,
    int Sequence,
    int Batches,
    bool Paused,
    string? CodeSha256,
    MemoryScanResult Result,
    GuestSweepCoverage Coverage,
    GuestMemoryMap Map);

// How much memory a sweep may use. The defaults are the accepted budget.
public sealed record GuestSweepBudget
{
    // What one result may keep.
    public long Kept { get; init; } = 288L * 1024 * 1024;

    // What the earlier and the new result may keep together while the new one
    // is being made. The batch in flight comes on top.
    public long Together { get; init; } = 336L * 1024 * 1024;

    // A result beyond Small is refused when less than this is free.
    public long Free { get; init; } = 1024L * 1024 * 1024;

    public long Small { get; init; } = 32L * 1024 * 1024;

    // Physical memory that is free now; null when that is unknown.
    public Func<long?> FreeNow { get; init; } = HwProbe.AvailableMemory;
}

// Scans all memory the map proposes, one bounded snapshot at a time. It reads
// nothing the map does not propose now, checks the map and the boot before and
// after every batch, and returns a whole result or throws. An earlier step
// always stays as it was.
public sealed class GuestSweep
{
    public static readonly TimeSpan MaxSettle = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan SettleStep = TimeSpan.FromMilliseconds(500);

    private readonly GuestSnapshotSession _session;
    private readonly IGuestMemoryMapSource _maps;
    private readonly GuestSweepBudget _budget;
    private readonly TimeProvider _clock;

    public GuestSweep(
        GuestSnapshotSession session, IGuestMemoryMapSource maps, GuestSweepBudget? budget = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(maps);
        _session = session;
        _maps = maps;
        _budget = budget ?? new GuestSweepBudget();
        _clock = clock ?? TimeProvider.System;
    }

    public GuestSnapshotSession Session => _session;

    // What could be read now, from the log alone. Nothing is read from memory.
    public Task<GuestMemoryMap> MapAsync(CancellationToken cancellationToken) => _maps.ReadAsync(cancellationToken);

    // held: what the caller still keeps of an earlier result.
    public async Task<GuestSweepStep> FirstAsync(
        MemoryScanFormat format,
        MemoryScanFilter filter,
        int stride,
        IProgress<GuestSweepProgress>? progress = null,
        long held = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var map = await SettledAsync(progress, cancellationToken);
        return await FirstAsync(map, format, filter, stride, progress, held, cancellationToken);
    }

    private async Task<GuestSweepStep> FirstAsync(
        GuestMemoryMap map,
        MemoryScanFormat format,
        MemoryScanFilter filter,
        int stride,
        IProgress<GuestSweepProgress>? progress,
        long held,
        CancellationToken cancellationToken)
    {
        // An unknown value keeps everything. Better refused now than after a
        // long read.
        if (filter.Kind == MemoryScanKind.Unknown)
        {
            CheckBudget(map.ProposedBytes, held);
        }

        var matches = new PagedMatches(format.Width, stride, Reserve(held));
        var plan = GuestSweepPlan.First(map.Runs(), Math.Max(0, format.Width - stride));
        var run = new Run(plan.Sum(batch => batch.Sum(range => (long)range.Length)), progress);
        var confirmed = new List<GuestScanRange>();
        foreach (var batch in plan)
        {
            var (read, valid) = await ReadAsync(run, map, batch, cancellationToken);
            using var snapshot = read;
            foreach (var range in valid)
            {
                Cover(confirmed, range);
            }

            if (snapshot is not null)
            {
                await Task.Run(
                    () =>
                    {
                        // Holes can split a batch into more ranges than one
                        // scan takes; the limits stay those of one snapshot.
                        for (var at = 0; at < valid.Count; at += MemoryScanner.MaxRanges)
                        {
                            MemoryScanner.First(
                                snapshot.TryRead, valid.GetRange(at, Math.Min(MemoryScanner.MaxRanges, valid.Count - at)),
                                format, filter, stride, matches, cancellationToken);
                        }
                    },
                    cancellationToken);
                matches.Missing(snapshot.Unreadable.Sum(range => (long)range.Length) / stride);
            }
        }

        var (latest, gone) = await GoneAsync(map, cancellationToken);
        return run.Finish(
            matches.Finish(format, gone, null), GuestSweepCoverage.Create(map, latest, confirmed, gone), map, this);
    }

    // Refines an earlier step. Only pages that still hold candidates are read.
    // A candidate whose allocation changed since is dropped and counted as
    // unread: the same address now belongs to something else.
    public async Task<GuestSweepStep> NextAsync(
        GuestSweepStep previous,
        MemoryScanFilter filter,
        IProgress<GuestSweepProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(filter);
        if (previous.Result.Candidates is not PagedCandidates candidates)
        {
            throw new ArgumentException("The earlier result was not made by a sweep.", nameof(previous));
        }

        var format = previous.Result.Format;
        var plan = GuestSweepPlan.Next(candidates.Pages, previous.Map.Runs());
        var matches = new PagedMatches(format.Width, candidates.Stride, Reserve(previous.Result.Bytes));
        var run = new Run(GuestSweepPlan.Bytes(plan), progress) { Mark = previous.Mark };
        foreach (var batch in plan)
        {
            GuestSnapshot? read = null;
            List<GuestScanRange> valid = [];
            if (batch.Ranges.Count > 0)
            {
                (read, valid) = await ReadAsync(run, previous.Map, batch.Ranges, cancellationToken);
            }

            using var snapshot = read;
            await Task.Run(
                () =>
                {
                    bool Read(uint address, Span<byte> destination) =>
                        snapshot is not null && Inside(valid, address, destination.Length) && snapshot.TryRead(address, destination);
                    foreach (var page in batch.Pages)
                    {
                        MemoryScanner.Next(Read, page, format, filter, matches, cancellationToken);
                    }
                },
                cancellationToken);
        }

        // Nothing left to read: the boot still has to be the same one.
        if (run.Last is null)
        {
            var any = previous.Coverage.Regions.FirstOrDefault(region => region.Status == GuestRegionStatus.Confirmed)
                ?? throw Lost();
            var probe = new GuestScanRange(any.Range.Start, Math.Min(any.Range.Length, 8));
            (await ReadAsync(run, previous.Map, [probe], cancellationToken)).Snapshot?.Dispose();
        }

        var (latest, gone) = await GoneAsync(previous.Map, cancellationToken);
        return run.Finish(
            matches.Finish(format, gone, previous.Result.Key), previous.Coverage.Without(latest, gone), previous.Map, this);
    }

    // Pointer chains that lead to an address. One sweep collects the words that
    // can point into the covered memory; all levels are then searched in them,
    // and the chains known from earlier boots are followed in them.
    public async Task<PointerSearch> FindPointersAsync(
        GuestScanRange module,
        uint target,
        IReadOnlyList<PointerWindow> windows,
        int depth,
        IReadOnlyList<GuestPointerChain> known,
        IProgress<GuestSweepProgress>? progress = null,
        long held = 0,
        CancellationToken cancellationToken = default)
    {
        const GuestPointerWidth width = GuestPointerWidth.Bits32;
        var map = await SettledAsync(progress, cancellationToken);
        var runs = map.Runs();
        if (!runs.Any(run => run.Start <= target && target < run.End))
        {
            return PointerSearch.Empty;
        }

        static byte[] Word(uint value)
        {
            var bytes = new byte[sizeof(uint)];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            return bytes;
        }

        var slots = await FirstAsync(
            map,
            PointerDiscovery.Format(width),
            new MemoryScanFilter(MemoryScanKind.Between, Word(runs[0].Start), Word((uint)(runs[^1].End - 1))),
            (int)width,
            progress,
            held,
            cancellationToken);
        return await Task.Run(
            () => PointerDiscovery.Find(slots.Result, module, target, width, windows, depth, known, cancellationToken), cancellationToken);
    }

    // Reads one batch. The map is taken again directly before and after it: a
    // part that is not the same allocation both times is not read, or its
    // bytes are dropped. No snapshot when nothing of the batch is left. The
    // caller disposes it before the next batch.
    private async Task<(GuestSnapshot? Snapshot, List<GuestScanRange> Valid)> ReadAsync(
        Run run, GuestMemoryMap planned, IReadOnlyList<GuestScanRange> batch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var before = await ReadMapAsync(cancellationToken);
        var wanted = Keep(batch, before);

        // A change can split the batch further than one request allows. The
        // rest is left out rather than read unchecked.
        var asked = wanted.Count > GuestSnapshotRules.MaxRanges ? wanted.GetRange(0, GuestSnapshotRules.MaxRanges) : wanted;
        GuestSnapshot? snapshot = null;
        List<GuestScanRange> valid = [];
        if (asked.Count > 0)
        {
            snapshot = await _session.AcquireAsync(asked, run.Mark, cancellationToken);
            run.Mark = snapshot.Mark;
            run.Last = snapshot;
            run.Batches++;
            run.Paused &= snapshot.Consistency == SnapshotConsistency.Paused;
            asked = Keep(asked, await ReadMapAsync(cancellationToken));
            valid = GuestMemoryMap.Intersect(asked, snapshot.Readable);
        }

        run.Advance(batch.Sum(range => (long)range.Length));
        return (snapshot, valid);

        List<GuestScanRange> Keep(IReadOnlyList<GuestScanRange> ranges, GuestMemoryMap now)
        {
            var kept = new List<GuestScanRange>();
            foreach (var range in ranges)
            {
                kept.AddRange(now.Keep(range, planned));
            }

            return kept;
        }
    }

    // Everything the plan proposed that is not the same allocation any more.
    // An early batch can have read it before it went.
    private async Task<(GuestMemoryMap Latest, List<GuestScanRange> Gone)> GoneAsync(
        GuestMemoryMap planned, CancellationToken cancellationToken)
    {
        var latest = await ReadMapAsync(cancellationToken);
        var gone = new List<GuestScanRange>();
        foreach (var range in planned.Runs())
        {
            GuestSweepPlan.Complement(range, latest.Keep(range, planned), gone);
        }

        return (latest, gone);
    }

    private async Task<GuestMemoryMap> ReadMapAsync(CancellationToken cancellationToken)
    {
        var map = await _maps.ReadAsync(cancellationToken);
        return map.State == GuestMapState.Ended ? throw Lost() : map;
    }

    // Games free and allocate in bursts while they load. Waiting a little keeps
    // the sweep away from pages that are about to disappear.
    private async Task<GuestMemoryMap> SettledAsync(IProgress<GuestSweepProgress>? progress, CancellationToken cancellationToken)
    {
        var start = _clock.GetTimestamp();
        while (true)
        {
            var map = await ReadMapAsync(cancellationToken);
            if (!map.HasRecent || _clock.GetElapsedTime(start) >= MaxSettle)
            {
                return map;
            }

            progress?.Report(new GuestSweepProgress(GuestSweepPhase.Settling, 0, 0));
            await Task.Delay(SettleStep, _clock, cancellationToken);
        }
    }

    private GuestSnapshotException Lost()
    {
        _session.Invalidate();
        return new GuestSnapshotException(
            GuestSnapshotError.SessionChanged, "The boot ended or its log was replaced; its memory is gone.");
    }

    private Action<long> Reserve(long held)
    {
        long kept = 0;
        var large = false;
        return bytes =>
        {
            kept += bytes;
            if (kept > _budget.Kept || kept + held > _budget.Together)
            {
                throw new MemoryScanLimitException("The result would exceed its memory budget.", MemoryScanLimit.KeptBytes);
            }

            if (!large && kept > _budget.Small)
            {
                large = true;
                CheckFree();
            }
        };
    }

    private void CheckBudget(long bytes, long held)
    {
        if (bytes > _budget.Kept || bytes + held > _budget.Together)
        {
            throw new MemoryScanLimitException("An unknown value would exceed the memory budget.", MemoryScanLimit.KeptBytes);
        }

        if (bytes > _budget.Small)
        {
            CheckFree();
        }
    }

    private void CheckFree()
    {
        if (_budget.FreeNow() is { } free && free < _budget.Free)
        {
            throw new MemoryScanLimitException("The computer has too little free memory for this result.", MemoryScanLimit.FreeMemory);
        }
    }

    // Tails of neighbouring batches overlap; coverage counts them once.
    private static void Cover(List<GuestScanRange> covered, GuestScanRange range)
    {
        if (covered.Count > 0 && range.Start < covered[^1].End)
        {
            if (range.End <= covered[^1].End)
            {
                return;
            }

            var start = (uint)covered[^1].End;
            range = new GuestScanRange(start, (uint)(range.End - start));
        }

        GuestMemoryMap.Join(covered, range);
    }

    private static bool Inside(List<GuestScanRange> ranges, uint address, int length)
    {
        var low = 0;
        var high = ranges.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (ranges[middle].End <= address)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low < ranges.Count && ranges[low].Start <= address && (ulong)address + (uint)length <= ranges[low].End;
    }

    private sealed class Run(long total, IProgress<GuestSweepProgress>? progress)
    {
        private long _read;

        public GuestSessionMark? Mark { get; set; }

        public GuestSnapshot? Last { get; set; }

        public int Batches { get; set; }

        public bool Paused { get; set; } = true;

        public void Advance(long bytes)
        {
            _read += bytes;
            progress?.Report(new GuestSweepProgress(GuestSweepPhase.Reading, _read, total));
        }

        public GuestSweepStep Finish(MemoryScanResult result, GuestSweepCoverage coverage, GuestMemoryMap map, GuestSweep owner)
        {
            var last = Last ?? throw new GuestSnapshotException(
                GuestSnapshotError.Incomplete, "Nothing that the map proposed could be read.");
            return owner._session.IsCurrent(last)
                ? new GuestSweepStep(
                    last.Game, last.Title, last.Provenance, last.Session, last.Mark, last.Sequence, Batches, Paused,
                    last.CodeSha256, result, coverage, map)
                : throw new GuestSnapshotException(GuestSnapshotError.SessionChanged, "The session ended during the sweep.");
        }
    }
}
