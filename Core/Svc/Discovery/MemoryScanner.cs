using System.Buffers;

namespace R3Config.Svc.Discovery;

public static class MemoryScanner
{
    public const int ChunkBytes = 16 * 1024;
    public const int MaxScanBytes = 16 * 1024 * 1024;
    public const int MaxRanges = 128;

    // Every aligned 32-bit value of a full scan, so that an unknown first value
    // can be narrowed down over the whole 16 MiB.
    public const int MaxCandidates = MaxScanBytes / 4;
    public const int MaxCandidateValueBytes = MaxScanBytes;
    private const int MaxPatternWidth = 64;
    private const ulong GuestAddressEnd = 1UL << 32;

    // Ranges are disjoint and independently searchable. A value has to fit
    // wholly within its range. Stride aligns addresses relative to guest zero.
    public static MemoryScanResult First(
        GuestMemoryRead read,
        IReadOnlyList<GuestScanRange> ranges,
        MemoryScanFormat format,
        MemoryScanFilter filter,
        int stride = 1,
        CancellationToken cancellationToken = default)
    {
        var matches = new FlatMatches(format.Width);
        First(read, ranges, format, filter, stride, matches, cancellationToken);
        return matches.Finish(format, null);
    }

    // The same scan into another storage. One call obeys the limits of one
    // snapshot; a sweep makes several, in ascending order.
    internal static void First(
        GuestMemoryRead read,
        IReadOnlyList<GuestScanRange> ranges,
        MemoryScanFormat format,
        MemoryScanFilter filter,
        int stride,
        MemoryScanSink matches,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(ranges);
        ArgumentOutOfRangeException.ThrowIfLessThan(stride, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(stride, 64);
        cancellationToken.ThrowIfCancellationRequested();

        var width = format.Width;
        var rule = PrepareFilter(format, filter, next: false);
        var ordered = ValidateRanges(ranges);
        var step = (ulong)stride;
        var blockStep = (ulong)(ChunkBytes / stride * stride);
        var buffer = new byte[ChunkBytes + width - 1];
        Span<byte> fallback = stackalloc byte[width];

        foreach (var range in ordered)
        {
            ulong start = range.Start;
            start += (step - start % step) % step;
            for (var block = start; block + (ulong)width <= range.End; block += blockStep)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var bytes = (int)Math.Min((ulong)buffer.Length, range.End - block);
                var haveBlock = read((uint)block, buffer.AsSpan(0, bytes));
                var end = Math.Min(block + blockStep, range.End - (ulong)width + 1);
                for (var address = block; address < end; address += step)
                {
                    var position = (int)(address - block);
                    if ((position & 0xFF) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    if (haveBlock)
                    {
                        matches.Observe((uint)address, buffer.AsSpan(position, width), default, format, rule);
                    }
                    else if (read((uint)address, fallback))
                    {
                        matches.Observe((uint)address, fallback, default, format, rule);
                    }
                    else
                    {
                        matches.Missing();
                    }
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    public static MemoryScanResult Next(
        GuestMemoryRead read,
        MemoryScanResult previous,
        MemoryScanFilter filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(previous);
        cancellationToken.ThrowIfCancellationRequested();
        var format = previous.Format;
        var rule = PrepareFilter(format, filter, next: true);
        var matches = new FlatMatches(format.Width);
        Span<byte> value = stackalloc byte[format.Width];
        for (var index = 0; index < previous.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var address = previous.AddressAt(index);
            if (read(address, value))
            {
                matches.Observe(address, value, previous.ValueAt(index), format, rule);
            }
            else
            {
                matches.Missing();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return matches.Finish(format, previous.Key);
    }

    // Refines one page of a sweep. The page is read once; where that fails,
    // each candidate is tried alone.
    internal static void Next(
        GuestMemoryRead read,
        CandidatePage page,
        MemoryScanFormat format,
        MemoryScanFilter filter,
        PagedMatches matches,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rule = PrepareFilter(format, filter, next: true);
        var width = format.Width;
        var extent = page.Extent;
        Span<byte> bytes = stackalloc byte[CandidatePage.Size + MaxPatternWidth];
        bytes = bytes[..(int)extent.Length];
        var havePage = read(extent.Start, bytes);
        matches.Refine(page);
        var cursor = 0;
        for (var rank = 0; page.Next(ref cursor) is >= 0 and var offset; rank++)
        {
            var address = page.Start + (uint)offset;
            var value = bytes.Slice((int)(address - extent.Start), width);
            if (havePage || read(address, value))
            {
                matches.Observe(address, value, page.ValueAt(rank, offset), format, rule);
            }
            else
            {
                matches.Missing();
            }
        }
    }

    private static GuestScanRange[] ValidateRanges(IReadOnlyList<GuestScanRange> ranges)
    {
        if (ranges.Count is 0 or > MaxRanges)
        {
            throw new ArgumentException("Supply 1 to 128 scan ranges.", nameof(ranges));
        }

        var ordered = ranges.OrderBy(range => range.Start).ToArray();
        ulong size = 0;
        ulong previousEnd = 0;
        foreach (var range in ordered)
        {
            if (range.Length == 0 || range.Start < previousEnd || range.End > GuestAddressEnd)
            {
                throw new ArgumentException("Scan ranges must be nonempty, disjoint and within guest memory.", nameof(ranges));
            }

            previousEnd = range.End;
            size += range.Length;
        }

        if (size > MaxScanBytes)
        {
            throw new MemoryScanLimitException("The requested scan exceeds 16 MiB.");
        }

        return ordered;
    }

    private static MemoryScanFilter PrepareFilter(MemoryScanFormat format, MemoryScanFilter filter, bool next)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var kind = filter.Kind;
        if (!Enum.IsDefined(kind) ||
            (!next && kind is MemoryScanKind.Changed or MemoryScanKind.Unchanged or MemoryScanKind.Increased or MemoryScanKind.Decreased) ||
            (next && kind == MemoryScanKind.Unknown) ||
            (format.Type == MemoryValueType.BytePattern && kind is not (MemoryScanKind.Exact or MemoryScanKind.Unknown or MemoryScanKind.Changed or MemoryScanKind.Unchanged)))
        {
            throw new ArgumentException("This filter is unavailable for the scan stage or value type.", nameof(filter));
        }

        var needsValue = kind is MemoryScanKind.Exact or MemoryScanKind.GreaterThan or MemoryScanKind.LessThan or MemoryScanKind.Between;
        if (filter.Value.Length != (needsValue ? format.Width : 0) ||
            filter.Upper.Length != (kind == MemoryScanKind.Between ? format.Width : 0))
        {
            throw new ArgumentException("Search operands must have the exact guest value width.", nameof(filter));
        }

        var low = filter.Value.ToArray();
        var high = filter.Upper.ToArray();
        if ((needsValue && format.Compare(low, low) is null) ||
            (kind == MemoryScanKind.Between && format.Compare(low, high) is not <= 0))
        {
            throw new ArgumentException("Search operands must be ordered numbers.", nameof(filter));
        }

        return new MemoryScanFilter(kind, low, high);
    }

    private sealed class FlatMatches(int width) : MemoryScanSink
    {
        private readonly List<uint> _addresses = [];
        private readonly ArrayBufferWriter<byte> _values = new();
        private readonly int _limit = Math.Min(MaxCandidates, MaxCandidateValueBytes / width);

        protected override void Add(uint address, ReadOnlySpan<byte> value, ReadOnlySpan<byte> previous)
        {
            if (_addresses.Count == _limit)
            {
                throw new MemoryScanLimitException("Too many candidates. Narrow the range or increase the stride.");
            }

            _addresses.Add(address);
            _values.Write(value);
        }

        public MemoryScanResult Finish(MemoryScanFormat format, object? previousKey) => new(
            format, new FlatCandidates([.. _addresses], _values.WrittenSpan.ToArray(), width), Examined, Unread, previousKey);
    }
}

// Receives every examined address and keeps the ones the filter accepts.
internal abstract class MemoryScanSink
{
    public long Examined { get; private set; }

    public long Unread { get; private set; }

    public void Missing(long count = 1)
    {
        Examined += count;
        Unread += count;
    }

    public void Observe(
        uint address, ReadOnlySpan<byte> value, ReadOnlySpan<byte> previous, MemoryScanFormat format, MemoryScanFilter filter)
    {
        Examined++;
        if (filter.Accepts(value, previous, format))
        {
            Add(address, value, previous);
        }
    }

    protected abstract void Add(uint address, ReadOnlySpan<byte> value, ReadOnlySpan<byte> previous);
}
