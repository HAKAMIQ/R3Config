using System.Buffers.Binary;

namespace R3Config.Svc.Discovery;

// The slots that point into the places a search asks for, value and slot in one
// sorted word each. A game holds tens of millions of words that could be
// pointers; one level of a search needs few of them. So each level collects its
// own, by the 4 KiB page they point into. Pages beside the asked ones do no
// harm: the search looks up exact values.
internal sealed class PointerSlotIndex(MemoryScanResult slots, GuestPointerWidth width, CancellationToken cancellationToken)
{
    private const int PageShift = 12;
    private const int Words = 1 << (32 - PageShift - 6);

    // Above this share of all slots everything is collected once and kept:
    // the next levels would ask for most of it again.
    private const int KeepAllShare = 4;

    private ulong[] _wanted = new ulong[Words];
    private ulong[] _held = new ulong[Words];
    private ulong[] _index = [];

    // Asks for the slots whose value lies between the two, both included.
    public void Want(long lowest, long highest)
    {
        for (var page = lowest >> PageShift; page <= highest >> PageShift; page++)
        {
            _wanted[page >> 6] |= 1UL << (int)(page & 63);
        }
    }

    // The sorted slots for everything asked since the last call.
    public ulong[] Take()
    {
        var held = true;
        for (var word = 0; word < Words && held; word++)
        {
            held = (_wanted[word] & ~_held[word]) == 0;
        }

        if (!held)
        {
            _index = [];
            var count = Collect([]);
            if (count > slots.Count / KeepAllShare)
            {
                Array.Fill(_wanted, ulong.MaxValue);
                count = Collect([]);
            }

            var index = new ulong[count];
            Collect(index);
            cancellationToken.ThrowIfCancellationRequested();
            Array.Sort(index);
            _index = index;
            (_wanted, _held) = (_held, _wanted);
        }

        Array.Clear(_wanted);
        return _index;
    }

    public static ulong ReadPointer(ReadOnlySpan<byte> bytes, GuestPointerWidth width) =>
        width == GuestPointerWidth.Bits32
            ? BinaryPrimitives.ReadUInt32BigEndian(bytes)
            : BinaryPrimitives.ReadUInt64BigEndian(bytes);

    // Counts the wanted slots, and stores them when there is room for them.
    private int Collect(ulong[] into)
    {
        var count = 0;
        if (slots.Candidates is not PagedCandidates paged)
        {
            for (var at = 0; at < slots.Count; at++)
            {
                if ((at & 0xFFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                Add(slots.AddressAt(at), slots.ValueAt(at), into, ref count);
            }

            return count;
        }

        foreach (var page in paged.Pages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var cursor = 0;
            for (var rank = 0; page.Next(ref cursor) is >= 0 and var offset; rank++)
            {
                Add(page.Start + (uint)offset, page.ValueAt(rank, offset), into, ref count);
            }
        }

        return count;
    }

    private void Add(uint slot, ReadOnlySpan<byte> bytes, ulong[] into, ref int count)
    {
        var value = ReadPointer(bytes, width);
        if (value is 0 or > uint.MaxValue || (_wanted[value >> (PageShift + 6)] >> (int)((value >> PageShift) & 63) & 1) == 0)
        {
            return;
        }

        if (into.Length > 0)
        {
            into[count] = (value << 32) | slot;
        }

        count++;
    }
}
