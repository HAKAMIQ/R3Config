namespace R3Config.Svc.Discovery;

public enum GuestRegionKind
{
    // Writable PT_LOAD segments of the main executable.
    Static,
    Heap,
    Shared,
    Virtual
}

// The log only proposes. A range is Confirmed when PINE returned its bytes in
// the scan that reports it, and that holds for that scan alone.
public enum GuestRegionStatus
{
    Proposed,
    Confirmed,
    Excluded
}

public enum GuestExclusion
{
    None,

    // Main memory the game gave to the graphics card. Reading a page the
    // emulator protects there makes it flush and can stall the game.
    Graphics,

    // Allocated only moments ago, which is when games also free memory.
    Recent,

    // Emulator areas that are never game data: video, stack and SPU.
    Reserved,

    // Probed, and the emulator does not let it be read.
    Unreadable,

    // Freed, replaced or remapped between the plan and the read.
    Changed
}

public enum GuestMapState
{
    // The boot's allocations were followed without a gap that is known.
    Current,

    // The log gives no usable allocations: only the static data is proposed.
    StaticOnly,

    // The boot stopped, another one began or the log was replaced.
    Ended
}

// Id names one allocation: the log offset of the line that made it. The same
// addresses allocated again have another Id.
public sealed record GuestMemoryRegion(
    GuestScanRange Range,
    GuestRegionKind Kind,
    GuestRegionStatus Status,
    GuestExclusion Reason,
    long Id);

// What one boot's log says about guest memory at one moment. It is never proof
// that the list is complete or that a page is still mapped.
public sealed class GuestMemoryMap
{
    private readonly GuestMemoryRegion[] _regions;
    private readonly GuestMemoryRegion[] _proposed;

    internal GuestMemoryMap(GuestMapState state, IEnumerable<GuestMemoryRegion> regions, bool exact)
    {
        State = state;
        _regions = [.. regions.OrderBy(region => region.Range.Start)];
        for (var index = 1; index < _regions.Length; index++)
        {
            if (_regions[index].Range.Start < _regions[index - 1].Range.End)
            {
                throw new ArgumentException("Memory regions must not overlap.", nameof(regions));
            }
        }

        _proposed = [.. _regions.Where(region => region.Status == GuestRegionStatus.Proposed)];
        Exact = exact && state == GuestMapState.Current;
    }

    public GuestMapState State { get; }

    public IReadOnlyList<GuestMemoryRegion> Regions => _regions;

    public IReadOnlyList<GuestMemoryRegion> Proposed => _proposed;

    // Every size in the map is known. Only then does a share of it mean
    // anything; a missing or unsized allocation makes the total unknown.
    public bool Exact { get; }

    public bool HasRecent => _regions.Any(region => region.Reason == GuestExclusion.Recent);

    public long ProposedBytes => _proposed.Sum(region => (long)region.Range.Length);

    // The parts of a range that both maps propose as the same allocation.
    // Neighbouring parts are joined, because guest addresses continue there.
    internal List<GuestScanRange> Keep(GuestScanRange range, GuestMemoryMap earlier)
    {
        var kept = new List<GuestScanRange>();
        foreach (var part in Parts(range))
        {
            foreach (var old in earlier.Parts(part.Range))
            {
                if (old.Id == part.Id)
                {
                    Join(kept, old.Range);
                }
            }
        }

        return kept;
    }

    // Proposed regions clipped to the range, ascending.
    private IEnumerable<GuestMemoryRegion> Parts(GuestScanRange range)
    {
        var low = 0;
        var high = _proposed.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_proposed[middle].Range.End <= range.Start)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        for (; low < _proposed.Length && _proposed[low].Range.Start < range.End; low++)
        {
            yield return _proposed[low] with { Range = Intersect(_proposed[low].Range, range) };
        }
    }

    // Ranges that touch, so that a value may cross the border between them.
    internal List<GuestScanRange> Runs()
    {
        var runs = new List<GuestScanRange>();
        foreach (var region in _proposed)
        {
            Join(runs, region.Range);
        }

        return runs;
    }

    internal static void Join(List<GuestScanRange> ranges, GuestScanRange next)
    {
        if (ranges.Count > 0 && ranges[^1].End == next.Start && ranges[^1].Length + (ulong)next.Length <= uint.MaxValue)
        {
            ranges[^1] = ranges[^1] with { Length = ranges[^1].Length + next.Length };
        }
        else
        {
            ranges.Add(next);
        }
    }

    // The ranges overlap.
    internal static GuestScanRange Intersect(GuestScanRange left, GuestScanRange right)
    {
        var start = Math.Max(left.Start, right.Start);
        return new GuestScanRange(start, (uint)(Math.Min(left.End, right.End) - start));
    }

    // Both lists are ascending and disjoint; so is the result.
    internal static List<GuestScanRange> Intersect(IReadOnlyList<GuestScanRange> left, IReadOnlyList<GuestScanRange> right)
    {
        var both = new List<GuestScanRange>();
        for (int first = 0, second = 0; first < left.Count && second < right.Count;)
        {
            if (left[first].Start < right[second].End && right[second].Start < left[first].End)
            {
                both.Add(Intersect(left[first], right[second]));
            }

            if (left[first].End < right[second].End)
            {
                first++;
            }
            else
            {
                second++;
            }
        }

        return both;
    }
}

// Names the memory a sweep may read, again before and after every batch.
public interface IGuestMemoryMapSource
{
    Task<GuestMemoryMap> ReadAsync(CancellationToken cancellationToken);
}

// Ranges that are known beforehand and do not change.
public sealed class GuestFixedMemoryMap(IReadOnlyList<GuestScanRange> ranges) : IGuestMemoryMapSource
{
    private readonly GuestMemoryMap _map = new(
        GuestMapState.Current,
        ranges.Select((range, index) => new GuestMemoryRegion(
            range, GuestRegionKind.Static, GuestRegionStatus.Proposed, GuestExclusion.None, -1 - index)),
        exact: true);

    public Task<GuestMemoryMap> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(_map);
}
