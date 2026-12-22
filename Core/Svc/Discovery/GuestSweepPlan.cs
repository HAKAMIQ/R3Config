namespace R3Config.Svc.Discovery;

// Splits guest memory into requests that one snapshot may make: at most 16 MiB
// and 128 ranges each, in ascending order.
internal static class GuestSweepPlan
{
    private const int PageSize = CandidatePage.Size;

    // What one more request costs, as bytes that could be read meanwhile. Used
    // only to choose between many small ranges and fewer larger ones.
    private const long RequestCost = 2 * 1024 * 1024;

    // For a first scan. tail: how far a value that starts on the last slot of
    // a part reaches into the next one. A part is read with its tail but only
    // starts before its end belong to it, so nothing is missed or found twice.
    public static List<List<GuestScanRange>> First(
        IReadOnlyList<GuestScanRange> runs, int tail, int maxBytes = GuestSnapshotRules.MaxBytes, int maxRanges = GuestSnapshotRules.MaxRanges)
    {
        var batches = new List<List<GuestScanRange>>();
        var batch = new List<GuestScanRange>();
        long room = maxBytes;
        foreach (var run in runs)
        {
            ulong cursor = run.Start;
            while (cursor < run.End)
            {
                var end = run.End;
                if (batch.Count < maxRanges && (long)(end - cursor) > room)
                {
                    end = (cursor + (ulong)Math.Max(0, room - tail)) & ~(ulong)(PageSize - 1);
                }

                if (batch.Count == maxRanges || end <= cursor)
                {
                    Close();
                    continue;
                }

                var read = Math.Min(end + (ulong)tail, run.End) - cursor;
                batch.Add(new GuestScanRange((uint)cursor, (uint)read));
                room -= (long)read;
                cursor = end;
            }
        }

        Close();
        return batches;

        void Close()
        {
            if (batch.Count > 0)
            {
                batches.Add(batch);
                batch = [];
                room = maxBytes;
            }
        }
    }

    public sealed record Refinement(IReadOnlyList<CandidatePage> Pages, IReadOnlyList<GuestScanRange> Ranges);

    // For a refinement: only the parts of pages that hold candidates, and the
    // gaps between them where reading on is cheaper than asking again. allowed
    // are the ranges that may be read at all, ascending and disjoint.
    public static List<Refinement> Next(IReadOnlyList<CandidatePage> pages, IReadOnlyList<GuestScanRange> allowed)
    {
        List<Refinement>? best = null;
        var lowest = long.MaxValue;
        for (var gap = 0; gap <= 4096; gap = gap == 0 ? 1 : gap * 2)
        {
            var plan = Next(pages, allowed, gap * (long)PageSize);
            var cost = (plan.Count * RequestCost) + Bytes(plan);
            if (cost < lowest)
            {
                (best, lowest) = (plan, cost);
            }
        }

        return best ?? [];
    }

    // What a range has beyond the kept parts of it.
    public static void Complement(GuestScanRange range, IReadOnlyList<GuestScanRange> kept, List<GuestScanRange> rest)
    {
        ulong cursor = range.Start;
        foreach (var part in kept)
        {
            Add(part.Start);
            cursor = part.End;
        }

        Add(range.End);

        void Add(ulong end)
        {
            if (cursor < end)
            {
                rest.Add(new GuestScanRange((uint)cursor, (uint)(end - cursor)));
            }
        }
    }

    public static long Bytes(IEnumerable<Refinement> plan) => plan.Sum(batch => batch.Ranges.Sum(range => (long)range.Length));

    private static List<Refinement> Next(IReadOnlyList<CandidatePage> pages, IReadOnlyList<GuestScanRange> allowed, long gap)
    {
        var plan = new List<Refinement>();
        var taken = new List<CandidatePage>();
        var ranges = new List<GuestScanRange>();
        long bytes = 0;
        var region = 0;
        foreach (var page in pages)
        {
            var wanted = page.Extent;
            while (region < allowed.Count && allowed[region].End <= wanted.Start)
            {
                region++;
            }

            // Parts of the page that may no longer be read are left out here;
            // their candidates are then counted as unread.
            var parts = new List<GuestScanRange>();
            for (var at = region; at < allowed.Count && allowed[at].Start < wanted.End; at++)
            {
                parts.Add(GuestMemoryMap.Intersect(allowed[at], wanted));
            }

            var added = Append(parts);
            if (ranges.Count > GuestSnapshotRules.MaxRanges || bytes > GuestSnapshotRules.MaxBytes)
            {
                ranges.RemoveRange(added.Count, ranges.Count - added.Count);
                if (added.Count > 0)
                {
                    ranges[^1] = added.Last;
                }

                Close();
                Append(parts);
            }

            taken.Add(page);
        }

        Close();
        return plan;

        // Returns what the list was, so that a page that does not fit can be
        // taken back.
        (int Count, GuestScanRange Last) Append(List<GuestScanRange> parts)
        {
            var before = (ranges.Count, ranges.Count > 0 ? ranges[^1] : default);
            foreach (var part in parts)
            {
                if (ranges.Count > 0 && part.Start <= ranges[^1].End + (ulong)gap && SameRun(ranges[^1], part))
                {
                    var last = ranges[^1];
                    var end = Math.Max(last.End, part.End);
                    bytes += (long)(end - last.End);
                    ranges[^1] = last with { Length = (uint)(end - last.Start) };
                }
                else
                {
                    ranges.Add(part);
                    bytes += part.Length;
                }
            }

            return before;
        }

        bool SameRun(GuestScanRange last, GuestScanRange part)
        {
            for (var at = region; at >= 0; at--)
            {
                if (allowed[at].Start <= last.Start)
                {
                    return allowed[at].End >= part.End;
                }
            }

            return false;
        }

        void Close()
        {
            if (taken.Count > 0)
            {
                plan.Add(new Refinement([.. taken], [.. ranges]));
                taken.Clear();
                ranges.Clear();
                bytes = 0;
            }
        }
    }
}
