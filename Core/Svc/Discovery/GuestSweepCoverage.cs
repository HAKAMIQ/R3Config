namespace R3Config.Svc.Discovery;

// Which memory a scan covered. Every byte of every region the map names is in
// Regions once: Confirmed when it was read, Excluded with its reason when not.
// Memory the log cannot name (thread stacks, the data of system modules) is
// not in it, so no coverage is ever the whole game.
public sealed class GuestSweepCoverage
{
    internal GuestSweepCoverage(GuestMapState map, bool exact, IReadOnlyList<GuestMemoryRegion> regions)
    {
        Map = map;
        Exact = exact;
        Regions = regions;
    }

    public GuestMapState Map { get; }

    // The total is known: the log accounts for every allocation and its size.
    public bool Exact { get; }

    public IReadOnlyList<GuestMemoryRegion> Regions { get; }

    public long ScannedBytes => Sum(GuestRegionStatus.Confirmed);

    public long ExcludedBytes => Sum(GuestRegionStatus.Excluded);

    public long KnownBytes => Regions.Sum(region => (long)region.Range.Length);

    // Percent of the known memory, or null when the total is not known. It is
    // rounded down: 100 means that nothing known was left out.
    public int? Percent => Exact && KnownBytes > 0 ? (int)(ScannedBytes * 100 / KnownBytes) : null;

    public long Excluded(GuestExclusion reason) =>
        Regions.Where(region => region.Reason == reason).Sum(region => (long)region.Range.Length);

    private long Sum(GuestRegionStatus status) =>
        Regions.Where(region => region.Status == status).Sum(region => (long)region.Range.Length);

    // Each list is ascending, disjoint and inside the map; what is in both was
    // read and then changed.
    internal static GuestSweepCoverage Create(
        GuestMemoryMap map, GuestMemoryMap latest, IReadOnlyList<GuestScanRange> confirmed, IReadOnlyList<GuestScanRange> changed)
    {
        var kept = new List<GuestScanRange>();
        foreach (var range in confirmed)
        {
            GuestSweepPlan.Complement(range, GuestMemoryMap.Intersect([range], changed), kept);
        }

        confirmed = kept;
        var regions = new List<GuestMemoryRegion>();
        foreach (var region in map.Regions)
        {
            if (region.Status != GuestRegionStatus.Proposed)
            {
                regions.Add(region);
                continue;
            }

            ulong cursor = region.Range.Start;
            foreach (var (part, read) in Parts(region.Range))
            {
                Emit(cursor, part.Start, GuestRegionStatus.Excluded, GuestExclusion.Unreadable);
                Emit(part.Start, part.End, read ? GuestRegionStatus.Confirmed : GuestRegionStatus.Excluded,
                    read ? GuestExclusion.None : GuestExclusion.Changed);
                cursor = part.End;
            }

            Emit(cursor, region.Range.End, GuestRegionStatus.Excluded, GuestExclusion.Unreadable);

            void Emit(ulong start, ulong end, GuestRegionStatus status, GuestExclusion reason)
            {
                if (start < end)
                {
                    regions.Add(region with { Range = new GuestScanRange((uint)start, (uint)(end - start)), Status = status, Reason = reason });
                }
            }
        }

        return new GuestSweepCoverage(latest.State, map.Exact && latest.Exact, regions);

        IEnumerable<(GuestScanRange Range, bool Read)> Parts(GuestScanRange range) =>
            GuestMemoryMap.Intersect([range], confirmed).Select(part => (part, true))
                .Concat(GuestMemoryMap.Intersect([range], changed).Select(part => (part, false)))
                .OrderBy(part => part.part.Start);
    }

    // After a refinement: what has changed since is no longer covered.
    internal GuestSweepCoverage Without(GuestMemoryMap latest, IReadOnlyList<GuestScanRange> changed)
    {
        var regions = new List<GuestMemoryRegion>();
        foreach (var region in Regions)
        {
            var cursor = (ulong)region.Range.Start;
            foreach (var part in region.Status == GuestRegionStatus.Confirmed ? GuestMemoryMap.Intersect([region.Range], changed) : [])
            {
                Emit(cursor, part.Start, region.Status, region.Reason);
                Emit(part.Start, part.End, GuestRegionStatus.Excluded, GuestExclusion.Changed);
                cursor = part.End;
            }

            Emit(cursor, region.Range.End, region.Status, region.Reason);

            void Emit(ulong start, ulong end, GuestRegionStatus status, GuestExclusion reason)
            {
                if (start < end)
                {
                    regions.Add(region with { Range = new GuestScanRange((uint)start, (uint)(end - start)), Status = status, Reason = reason });
                }
            }
        }

        return new GuestSweepCoverage(latest.State, Exact && latest.Exact, regions);
    }
}
