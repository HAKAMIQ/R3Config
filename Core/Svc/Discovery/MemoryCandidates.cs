using System.Numerics;

namespace R3Config.Svc.Discovery;

// Where a scan keeps what it found, in ascending address order.
internal interface IMemoryCandidates
{
    int Count { get; }

    long Bytes { get; }

    uint AddressAt(int index);

    ReadOnlySpan<byte> ValueAt(int index);
}

// Every address and value side by side: the form of a single scan.
internal sealed class FlatCandidates(uint[] addresses, byte[] values, int width) : IMemoryCandidates
{
    public int Count => addresses.Length;

    public long Bytes => ((long)addresses.Length * sizeof(uint)) + values.Length;

    public uint AddressAt(int index) => addresses[index];

    public ReadOnlySpan<byte> ValueAt(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
        return values.AsSpan(index * width, width);
    }
}

// The candidates of a sweep, page by page. Each page picks the smaller form,
// so a sweep never costs much more than the memory it covers.
internal sealed class PagedCandidates : IMemoryCandidates
{
    private readonly CandidatePage[] _pages;

    // Index of the first candidate of each page.
    private readonly int[] _starts;

    public PagedCandidates(CandidatePage[] pages, int stride)
    {
        Stride = stride;
        _pages = pages;
        _starts = new int[pages.Length];
        var count = 0;
        for (var index = 0; index < pages.Length; index++)
        {
            _starts[index] = count;
            count += pages[index].Count;
            Bytes += pages[index].Bytes;
        }

        Count = count;
    }

    public IReadOnlyList<CandidatePage> Pages => _pages;

    public int Stride { get; }

    public int Count { get; }

    public long Bytes { get; }

    public uint AddressAt(int index)
    {
        var page = Find(index, out var rank);
        return page.Start + (uint)page.OffsetAt(rank);
    }

    public ReadOnlySpan<byte> ValueAt(int index)
    {
        var page = Find(index, out var rank);
        return page.ValueAt(rank, page.OffsetAt(rank));
    }

    private CandidatePage Find(int index, out int rank)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
        var found = Array.BinarySearch(_starts, index);
        found = found >= 0 ? found : ~found - 1;
        rank = index - _starts[found];
        return _pages[found];
    }
}

// The candidates that start in one 4 KiB page. Few: an offset and a value for
// each. Many: one bit for each aligned slot beside a copy of the page. Slots
// that are not candidates read as zero there; nothing of them is kept.
internal sealed class CandidatePage
{
    public const int Size = 4096;

    // The bytes one page costs beyond its arrays, rounded up.
    private const int Overhead = 160;

    // One bitmap for every page whose slots are all candidates, by stride.
    private static readonly ulong[][] Full =
        [.. Enumerable.Range(0, 7).Select(shift => Enumerable.Repeat(ulong.MaxValue, Size / 64 >> shift).ToArray())];

    private readonly int _stride;
    private readonly int _width;
    private readonly ushort[]? _offsets;
    private readonly ulong[]? _bits;
    private readonly byte[] _values;

    private CandidatePage(uint start, int stride, int width, int count, ushort[]? offsets, ulong[]? bits, byte[] values)
    {
        Start = start;
        Count = count;
        _stride = stride;
        _width = width;
        _offsets = offsets;
        _bits = bits;
        _values = values;
    }

    public uint Start { get; }

    public int Count { get; }

    public long Bytes => Overhead + ((long)(_offsets?.Length ?? 0) * sizeof(ushort)) +
                         (_bits is null || ReferenceEquals(_bits, FullFor(_stride)) ? 0 : (long)_bits.Length * sizeof(ulong)) + _values.Length;

    // From the first byte of the first candidate to the last byte of the last.
    public GuestScanRange Extent
    {
        get
        {
            var first = OffsetAt(0);
            return new GuestScanRange(Start + (uint)first, (uint)(OffsetAt(Count - 1) - first + _width));
        }
    }

    // bits and image describe the whole page; image also holds the bytes of a
    // last value that crosses into the next page. same: every value equals the
    // one in earlier, whose arrays can then be used again.
    public static CandidatePage Create(
        uint start, int stride, int width, int count, ReadOnlySpan<ulong> bits, ReadOnlySpan<byte> image, CandidatePage? earlier, bool same)
    {
        if (same && earlier is not null && earlier.Count == count)
        {
            return earlier;
        }

        var shared = same && earlier?._bits is not null;
        if ((long)count * (sizeof(ushort) + width) <= (bits.Length * (long)sizeof(ulong)) + (shared ? 0 : image.Length))
        {
            var offsets = new ushort[count];
            var values = new byte[count * width];
            var index = 0;
            for (var word = 0; word < bits.Length; word++)
            {
                for (var rest = bits[word]; rest != 0; rest &= rest - 1)
                {
                    var offset = ((word * 64) + BitOperations.TrailingZeroCount(rest)) * stride;
                    offsets[index] = (ushort)offset;
                    image.Slice(offset, width).CopyTo(values.AsSpan(index++ * width));
                }
            }

            return new CandidatePage(start, stride, width, count, offsets, null, values);
        }

        return new CandidatePage(
            start, stride, width, count, null,
            count == Size / stride ? FullFor(stride) : bits.ToArray(),
            shared ? earlier!._values : image.ToArray());
    }

    private static ulong[] FullFor(int stride) => Full[BitOperations.Log2((uint)stride)];

    // What this page holds beyond what it shares with an earlier one.
    public long BytesBeyond(CandidatePage? earlier) =>
        ReferenceEquals(this, earlier) ? 0
        : Bytes - (earlier is not null && ReferenceEquals(_values, earlier._values) ? _values.Length : 0);

    public int OffsetAt(int rank)
    {
        if (_offsets is not null)
        {
            return _offsets[rank];
        }

        for (var word = 0; ; word++)
        {
            var rest = _bits![word];
            var count = BitOperations.PopCount(rest);
            if (rank >= count)
            {
                rank -= count;
                continue;
            }

            for (; rank > 0; rank--)
            {
                rest &= rest - 1;
            }

            return ((word * 64) + BitOperations.TrailingZeroCount(rest)) * _stride;
        }
    }

    public ReadOnlySpan<byte> ValueAt(int rank, int offset) =>
        _values.AsSpan(_offsets is null ? offset : rank * _width, _width);

    // The offset of the next candidate, or -1. cursor starts at zero.
    public int Next(ref int cursor)
    {
        if (_offsets is not null)
        {
            return cursor < _offsets.Length ? _offsets[cursor++] : -1;
        }

        while (cursor < _bits!.Length * 64)
        {
            var rest = _bits[cursor / 64] >> (cursor % 64);
            if (rest == 0)
            {
                cursor = ((cursor / 64) + 1) * 64;
                continue;
            }

            cursor += BitOperations.TrailingZeroCount(rest);
            return cursor++ * _stride;
        }

        return -1;
    }
}

// Collects candidates in address order and closes a page when the next one
// begins. It stops as soon as the budget would be exceeded.
internal sealed class PagedMatches : MemoryScanSink
{
    private readonly int _stride;
    private readonly int _width;
    private readonly Action<long> _reserve;
    private readonly ulong[] _bits;
    private readonly byte[] _image;
    private readonly List<CandidatePage> _pages = [];
    private uint _page;
    private int _count;
    private bool _same;
    private CandidatePage? _earlier;

    // reserve: called with the bytes of each finished page; throws when the
    // result may not grow any further.
    public PagedMatches(int width, int stride, Action<long> reserve)
    {
        if (!BitOperations.IsPow2(stride) || stride > 64)
        {
            throw new ArgumentException("A sweep needs a stride of 1, 2, 4, 8, 16, 32 or 64.", nameof(stride));
        }

        _width = width;
        _stride = stride;
        _reserve = reserve;
        _bits = new ulong[Math.Max(1, CandidatePage.Size / stride / 64)];
        _image = new byte[CandidatePage.Size + Math.Max(0, width - stride)];
    }

    // The page whose candidates are refined next; its arrays may be shared.
    public void Refine(CandidatePage earlier)
    {
        Flush();
        _page = earlier.Start;
        _earlier = earlier;
    }

    protected override void Add(uint address, ReadOnlySpan<byte> value, ReadOnlySpan<byte> previous)
    {
        var page = address & ~(uint)(CandidatePage.Size - 1);
        if (page != _page)
        {
            Flush();
            _page = page;
        }

        var offset = (int)(address - page);
        var slot = offset / _stride;
        _bits[slot / 64] |= 1UL << (slot % 64);
        value.CopyTo(_image.AsSpan(offset));
        _same = (_count++ == 0 || _same) && value.SequenceEqual(previous);
    }

    // gone: ranges whose memory is no longer what was read there, ascending
    // and disjoint. Candidates that touch them are dropped as unread.
    public MemoryScanResult Finish(MemoryScanFormat format, IReadOnlyList<GuestScanRange> gone, object? previousKey)
    {
        Flush();
        var found = _pages.ToArray();
        _pages.Clear();
        var next = 0;
        long dropped = 0;
        foreach (var page in found)
        {
            var extent = page.Extent;
            while (next < gone.Count && gone[next].End <= extent.Start)
            {
                next++;
            }

            if (next == gone.Count || gone[next].Start >= extent.End)
            {
                _pages.Add(page);
                continue;
            }

            Refine(page);
            var cursor = 0;
            for (var rank = 0; page.Next(ref cursor) is >= 0 and var offset; rank++)
            {
                var address = page.Start + (uint)offset;
                if (gone.Skip(next).TakeWhile(range => range.Start < (ulong)address + (uint)_width).Any(range => range.End > address))
                {
                    dropped++;
                }
                else
                {
                    var value = page.ValueAt(rank, offset);
                    Add(address, value, value);
                }
            }

            Flush();
        }

        return new MemoryScanResult(
            format, new PagedCandidates([.. _pages], _stride), Examined, Unread + dropped, previousKey);
    }

    private void Flush()
    {
        if (_count > 0)
        {
            var page = CandidatePage.Create(_page, _stride, _width, _count, _bits, _image, _earlier, _same);
            _reserve(page.BytesBeyond(_earlier));
            _pages.Add(page);
            Array.Clear(_bits);
            Array.Clear(_image);
            _count = 0;
        }

        _earlier = null;
    }
}
