using System.Globalization;
using System.Text.RegularExpressions;

namespace R3Config.Svc.Discovery;

// Follows the memory calls of one boot, line by line. The formats and their
// meaning come from the RPCS3 source, not from a game:
//   allocations and found addresses are logged after the call succeeded;
//   free, unmap, map_shared and iomap are logged when the call is made.
// So a free always withdraws a region, and a claim that contradicts a region
// that should still exist withdraws every dynamic region of the boot.
internal sealed partial class GuestMemoryLog
{
    public static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(10);

    private const uint PageSize = 0x1_0000;
    private const uint GraphicsPage = 0x10_0000;
    private const uint ReservedStart = 0xC000_0000;
    private const uint LargestIoMap = 0x2000_0000;

    // From here up RPCS3 maps only memory with 1 MiB pages for the graphics
    // card. Below it 64 KiB pages are accepted too.
    private const uint LargePagesStart = 0x2000_0000;

    private readonly GuestScanRange[] _static;
    private readonly SortedDictionary<uint, Entry> _live = [];

    // Every page the game gave to the graphics card. Taking it back
    // (sys_rsx_context_iounmap) only clears a table, so the emulator can still
    // protect the page and it stays hidden.
    private readonly HashSet<uint> _graphics = [];
    private uint _smallestShared;
    private uint _largestShared;
    private bool _contradiction;
    private bool _gap;
    private bool _seen;

    public GuestMemoryLog(IReadOnlyList<GuestScanRange> staticRanges)
    {
        _static = [.. staticRanges.OrderBy(range => range.Start)];
    }

    // Sure: the line was logged after the call succeeded.
    private sealed record Entry(uint Length, GuestRegionKind Kind, long Id, TimeSpan Stamp, DateTime Seen, bool Sure);

    // Cheap test that keeps ordinary log lines away from the patterns.
    public static bool MayMatter(ReadOnlySpan<byte> line) =>
        line.IndexOf("sys_memory_"u8) >= 0 || line.IndexOf("sys_mmapper_"u8) >= 0 ||
        line.IndexOf("sys_vm_"u8) >= 0 || line.IndexOf("sys_rsx_context_iomap"u8) >= 0;

    // offset: where the line starts in the log. seen: when it was read.
    public void Feed(string line, long offset, DateTime seen)
    {
        if (_contradiction || !CallPattern().IsMatch(line))
        {
            return;
        }

        // A memory call whose line is not understood may hide a free.
        var match = LinePattern().Match(line);
        if (!match.Success || !TryStamp(match, out var stamp))
        {
            _contradiction = true;
            return;
        }

        var rest = match.Groups["rest"].Value;
        switch (match.Groups["call"].Value)
        {
            case "sys_memory_allocate" or "sys_memory_allocate_from_container":
                if (rest.StartsWith("(): Allocated", StringComparison.Ordinal))
                {
                    Add(AllocatedPattern().Match(rest), GuestRegionKind.Heap);
                }

                break;
            case "sys_vm_memory_map" or "sys_vm_memory_map_different":
                if (rest.StartsWith("(): Found", StringComparison.Ordinal))
                {
                    Add(AreaPattern().Match(rest), GuestRegionKind.Virtual);
                }

                break;
            case "sys_memory_free" or "sys_vm_unmap" or "sys_mmapper_unmap_shared_memory":
                Remove(AddressPattern().Match(rest));
                break;
            case "sys_mmapper_allocate_shared_memory" or "sys_mmapper_allocate_shared_memory_from_container" or
                 "sys_mmapper_allocate_shared_memory_ext" or "sys_mmapper_allocate_shared_memory_from_container_ext":
                if (!rest.StartsWith("():", StringComparison.Ordinal))
                {
                    Create(SizePattern().Match(rest));
                }

                break;
            case "sys_mmapper_search_and_map":
                if (rest.StartsWith("(): Found", StringComparison.Ordinal))
                {
                    MapShared(FoundPattern().Match(rest), succeeded: true);
                }

                break;
            case "sys_mmapper_map_shared_memory":
                MapShared(AddressPattern().Match(rest), succeeded: false);
                break;
            // "(): RSX is not idle" is a remark about the call before it.
            case "sys_rsx_context_iomap" when !rest.StartsWith("():", StringComparison.Ordinal):
                MapGraphics(IoMapPattern().Match(rest));
                break;
        }

        return;

        void Add(Match found, GuestRegionKind kind)
        {
            _seen = true;
            if (Hex(found, "addr") is { } start && Hex(found, "size") is { } size)
            {
                Place(start, size, kind, sure: true);
            }
            else
            {
                _contradiction = true;
            }
        }

        void Place(uint start, uint size, GuestRegionKind kind, bool sure)
        {
            // A mapping that was only attempted gives way to a proven one.
            foreach (var attempt in Overlapping(start, size).Where(other => !_live[other].Sure).ToArray())
            {
                _live.Remove(attempt);
            }

            if (size == 0 || start == 0 || start % PageSize != 0 || size % PageSize != 0 ||
                (ulong)start + size > NclGuestImage.AddressSpaceEnd || Overlapping(start, size).Any())
            {
                _contradiction = true;
                return;
            }

            _live.Add(start, new Entry(size, kind, offset, stamp, seen, sure));
        }

        void Remove(Match freed)
        {
            _seen = true;
            if (Hex(freed, "addr") is not { } start)
            {
                _contradiction = true;
                return;
            }

            if (!_live.Remove(start, out var entry))
            {
                // Its allocation was not logged, so others may be missing too.
                _gap = true;
                return;
            }

            // RPCS3 ends the mapping and the protection of freed memory only
            // when it has 1 MiB pages (_page_unmap in vm.cpp and
            // on_notify_pre_memory_unmapped in RSXThread.cpp). Other pages
            // stay hidden, whatever is allocated there later.
            for (var page = start / GraphicsPage; start >= LargePagesStart && page < (start / GraphicsPage) + (entry.Length / GraphicsPage); page++)
            {
                _graphics.Remove(page);
            }
        }

        void Create(Match created)
        {
            if (Hex(created, "size") is not { } size || size == 0)
            {
                _contradiction = true;
                return;
            }

            _smallestShared = _smallestShared == 0 ? size : Math.Min(_smallestShared, size);
            _largestShared = Math.Max(_largestShared, size);
        }

        // The log never says how large a mapping is, only the sizes of all
        // objects that were created. The smallest of them is a safe lower
        // bound for each mapping; it is exact when all are equal.
        void MapShared(Match mapped, bool succeeded)
        {
            _seen = true;
            if (Hex(mapped, "addr") is not { } start)
            {
                _contradiction = true;
                return;
            }

            if (_smallestShared == 0)
            {
                _gap = true;
            }
            else if (succeeded)
            {
                Place(start, _smallestShared, GuestRegionKind.Shared, sure: true);
            }
            else if (start != 0 && start % PageSize == 0 && _smallestShared % PageSize == 0 &&
                     (ulong)start + _smallestShared <= NclGuestImage.AddressSpaceEnd && !Overlapping(start, _smallestShared).Any())
            {
                // Logged before it ran, so an occupied address means it failed.
                Place(start, _smallestShared, GuestRegionKind.Shared, sure: false);
            }
        }
    }

    public GuestMemoryMap Build(DateTime processStartedUtc, DateTime nowUtc)
    {
        var dynamic = _seen && !_contradiction && !_static.Any(range => Overlapping(range.Start, range.Length).Any());
        var regions = new List<GuestMemoryRegion>();
        for (var index = 0; index < _static.Length; index++)
        {
            Split(_static[index], GuestRegionKind.Static, GuestExclusion.None, -1 - index);
        }

        var unsized = false;
        foreach (var (start, entry) in dynamic ? _live : [])
        {
            // Two clocks: the log counts from the start of the emulator, and
            // the line cannot be older than the moment it was first read.
            var age = nowUtc - (processStartedUtc + entry.Stamp);
            var settled = age >= SettleTime || nowUtc - entry.Seen >= SettleTime;
            unsized |= entry.Kind == GuestRegionKind.Shared && _smallestShared != _largestShared;
            Split(new GuestScanRange(start, entry.Length), entry.Kind, settled ? GuestExclusion.None : GuestExclusion.Recent, entry.Id);
        }

        return new GuestMemoryMap(
            dynamic ? GuestMapState.Current : GuestMapState.StaticOnly, regions, exact: !_gap && !unsized);

        void Split(GuestScanRange range, GuestRegionKind kind, GuestExclusion reason, long id)
        {
            var part = range.Start;
            var partReason = Reason(part);
            for (var next = ((ulong)range.Start / GraphicsPage + 1) * GraphicsPage; next < range.End; next += GraphicsPage)
            {
                var nextReason = Reason((uint)next);
                if (nextReason != partReason)
                {
                    Emit((uint)(next - part));
                    part = (uint)next;
                    partReason = nextReason;
                }
            }

            Emit((uint)(range.End - part));

            void Emit(uint length) => regions.Add(new GuestMemoryRegion(
                new GuestScanRange(part, length),
                kind,
                partReason == GuestExclusion.None ? GuestRegionStatus.Proposed : GuestRegionStatus.Excluded,
                partReason,
                id));

            GuestExclusion Reason(uint address) =>
                address >= ReservedStart ? GuestExclusion.Reserved
                : _graphics.Contains(address / GraphicsPage) ? GuestExclusion.Graphics
                : reason;
        }
    }

    // The emulator ignores a call with bad arguments, and so does this.
    private void MapGraphics(Match mapped)
    {
        if (Hex(mapped, "io") is not { } io || Hex(mapped, "addr") is not { } address || Hex(mapped, "size") is not { } size)
        {
            _contradiction = true;
            return;
        }

        if (!ValidIo(io, size) || address % GraphicsPage != 0 || (ulong)address + size > NclGuestImage.AddressSpaceEnd)
        {
            return;
        }

        for (var index = 0u; index < size / GraphicsPage; index++)
        {
            _graphics.Add(address / GraphicsPage + index);
        }
    }

    private static bool ValidIo(uint io, uint size) =>
        size is > 0 and <= LargestIoMap && io % GraphicsPage == 0 && size % GraphicsPage == 0 &&
        (ulong)io + size <= NclGuestImage.AddressSpaceEnd;

    private IEnumerable<uint> Overlapping(uint start, uint size)
    {
        var end = (ulong)start + size;
        foreach (var (other, entry) in _live)
        {
            if (other >= end)
            {
                yield break;
            }

            if ((ulong)other + entry.Length > start)
            {
                yield return other;
            }
        }
    }

    private static uint? Hex(Match match, string group) =>
        match.Success && uint.TryParse(
            match.Groups[group].ValueSpan, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static bool TryStamp(Match match, out TimeSpan stamp)
    {
        stamp = default;
        if (!int.TryParse(match.Groups["h"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var hours) ||
            hours > 100_000)
        {
            return false;
        }

        stamp = new TimeSpan(
            0,
            hours,
            int.Parse(match.Groups["m"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture),
            int.Parse(match.Groups["s"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture));
        return true;
    }

    [GeneratedRegex(
        @"\bsys_(?:memory|mmapper|vm|rsx)(?: TODO)?: (?:sys_memory_(?:allocate|free)|sys_mmapper_(?:allocate_shared_memory|search_and_map|map_shared_memory|unmap_shared_memory)|sys_vm_(?:memory_map|unmap)|sys_rsx_context_iomap)",
        RegexOptions.CultureInvariant)]
    private static partial Regex CallPattern();

    [GeneratedRegex(
        @"^\W*(?:[A-Z] )?(?<h>[0-9]+):(?<m>[0-5][0-9]):(?<s>[0-5][0-9])\.[0-9]{6} \{[^{}]*\} sys_(?:memory|mmapper|vm|rsx)(?: TODO)?: (?<call>sys_[a-z_]+)(?<rest>\(.*)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex LinePattern();

    [GeneratedRegex(@"^\(\): Allocated 0x(?<addr>[0-9a-f]{1,8}) address \(size=0x(?<size>[0-9a-f]{1,8})\)", RegexOptions.CultureInvariant)]
    private static partial Regex AllocatedPattern();

    [GeneratedRegex(@"^\(\): Found VM 0x(?<addr>[0-9a-f]{1,8}) area \(vsize=0x(?<size>[0-9a-f]{1,8})\)", RegexOptions.CultureInvariant)]
    private static partial Regex AreaPattern();

    [GeneratedRegex(@"^\(\): Found 0x(?<addr>[0-9a-f]{1,8}) address", RegexOptions.CultureInvariant)]
    private static partial Regex FoundPattern();

    [GeneratedRegex(@"^\(addr=0x(?<addr>[0-9a-f]{1,8})[,)]", RegexOptions.CultureInvariant)]
    private static partial Regex AddressPattern();

    [GeneratedRegex(@"^\([^)]*\bsize=0x(?<size>[0-9a-f]{1,8})[,)]", RegexOptions.CultureInvariant)]
    private static partial Regex SizePattern();

    [GeneratedRegex(
        @"^\(context_id=0x[0-9a-f]+, io=0x(?<io>[0-9a-f]{1,8}), ea=0x(?<addr>[0-9a-f]{1,8}), size=0x(?<size>[0-9a-f]{1,8})[,)]",
        RegexOptions.CultureInvariant)]
    private static partial Regex IoMapPattern();
}
