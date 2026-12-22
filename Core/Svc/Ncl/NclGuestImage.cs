using R3Config.Mdl;

namespace R3Config.Svc;

// Sparse 32-bit PS3 guest address space for the offline Opcode B reference
// model. It holds caller-supplied synthetic or evidence bytes only; it never
// reads a process. Addresses at or above 2^32 are always unmapped.
public sealed class NclGuestImage
{
    public const ulong AddressSpaceEnd = 0x1_0000_0000UL;

    private readonly Region[] _regions;

    private NclGuestImage(Region[] regions)
    {
        _regions = regions;
    }

    [Flags]
    internal enum RangeContent
    {
        None = 0,
        Immutable = 1,
        Mutable = 2,
        Volatile = 4,
        Unmapped = 8
    }

    public static NclGuestImage Create(IEnumerable<NclGuestRegion> regions)
    {
        ArgumentNullException.ThrowIfNull(regions);
        var list = new List<Region>();
        foreach (var region in regions)
        {
            ArgumentNullException.ThrowIfNull(region);
            ArgumentNullException.ThrowIfNull(region.Bytes);
            if (region.Bytes.Count == 0)
            {
                throw new ArgumentException("A guest region must not be empty.", nameof(regions));
            }

            var end = (ulong)region.Start + (ulong)region.Bytes.Count;
            if (end > AddressSpaceEnd)
            {
                throw new ArgumentException("A guest region must end inside the 32-bit address space.", nameof(regions));
            }

            list.Add(new Region(region.Start, end, region.Bytes.ToArray(), region.Class));
        }

        var sorted = list.OrderBy(region => region.Start).ToArray();
        for (var index = 1; index < sorted.Length; index++)
        {
            if (sorted[index].Start < sorted[index - 1].End)
            {
                throw new ArgumentException("Guest regions must not overlap.", nameof(regions));
            }
        }

        return new NclGuestImage(sorted);
    }

    public IReadOnlyList<NclGuestRegion> Regions =>
        _regions.Select(region => new NclGuestRegion(region.Start, region.Bytes.ToArray(), region.Class)).ToArray();

    public NclGuestImage Clone() =>
        new(_regions.Select(region => region with { Bytes = (byte[])region.Bytes.Clone() }).ToArray());

    public bool TryReadByte(ulong address, out byte value)
    {
        foreach (var region in _regions)
        {
            if (address >= region.Start && address < region.End)
            {
                value = region.Bytes[address - region.Start];
                return true;
            }
        }

        value = 0;
        return false;
    }

    // Read-only, exact copy across adjacent regions. A failed read can leave
    // a partial destination; consumers must discard it when false is returned.
    public bool TryRead(uint address, Span<byte> destination)
    {
        ulong cursor = address;
        foreach (var region in _regions)
        {
            if (cursor >= region.End)
            {
                continue;
            }

            if (cursor < region.Start || destination.IsEmpty)
            {
                break;
            }

            var count = (int)Math.Min((ulong)destination.Length, region.End - cursor);
            region.Bytes.AsSpan((int)(cursor - region.Start), count).CopyTo(destination);
            destination = destination[count..];
            cursor += (uint)count;
        }

        return destination.IsEmpty;
    }

    internal RangeContent Describe(ulong start, ulong end)
    {
        if (end <= start)
        {
            return RangeContent.None;
        }

        var content = RangeContent.None;
        var cursor = start;
        foreach (var region in _regions)
        {
            if (region.End <= cursor)
            {
                continue;
            }

            if (region.Start >= end)
            {
                break;
            }

            if (region.Start > cursor)
            {
                content |= RangeContent.Unmapped;
            }

            content |= region.Class switch
            {
                NclGuestRegionClass.ImmutableCode => RangeContent.Immutable,
                NclGuestRegionClass.StableMutable => RangeContent.Mutable,
                _ => RangeContent.Volatile
            };
            cursor = region.End;
            if (cursor >= end)
            {
                break;
            }
        }

        if (cursor < end)
        {
            content |= RangeContent.Unmapped;
        }

        return content;
    }

    // Fills buffer with the chunk at address; -1 marks an unmapped byte.
    // Returns whether the PRX read succeeds under the policy.
    internal bool TryReadChunk(ulong address, short[] buffer, NclChunkReadPolicy policy)
    {
        Array.Fill(buffer, (short)-1);
        var end = address + (ulong)buffer.Length;
        var covered = 0UL;
        var sawVolatile = false;
        foreach (var region in _regions)
        {
            if (region.End <= address)
            {
                continue;
            }

            if (region.Start >= end)
            {
                break;
            }

            var from = Math.Max(address, region.Start);
            var to = Math.Min(end, region.End);
            for (var cursor = from; cursor < to; cursor++)
            {
                buffer[cursor - address] = region.Bytes[cursor - region.Start];
            }

            covered += to - from;
            sawVolatile |= region.Class == NclGuestRegionClass.Volatile;
        }

        var unmapped = covered < (ulong)buffer.Length;
        return policy switch
        {
            NclChunkReadPolicy.Faithful => !unmapped,
            NclChunkReadPolicy.SkipUncertain => !unmapped && !sawVolatile,
            _ => true
        };
    }

    // All-or-nothing: a write that touches an unmapped byte changes nothing.
    internal bool TryWrite(ulong address, IReadOnlyList<byte> bytes)
    {
        var end = address + (ulong)bytes.Count;
        if ((Describe(address, end) & RangeContent.Unmapped) != 0)
        {
            return false;
        }

        foreach (var region in _regions)
        {
            if (region.End <= address || region.Start >= end)
            {
                continue;
            }

            var from = Math.Max(address, region.Start);
            var to = Math.Min(end, region.End);
            for (var cursor = from; cursor < to; cursor++)
            {
                region.Bytes[cursor - region.Start] = bytes[(int)(cursor - address)];
            }
        }

        return true;
    }

    // Coalesced byte runs where this image differs from original, which must
    // have the same region layout (a Clone of it).
    internal IReadOnlyList<NclGuestWrite> DiffFrom(NclGuestImage original)
    {
        if (original._regions.Length != _regions.Length)
        {
            throw new ArgumentException("Images must share one region layout.", nameof(original));
        }

        var runs = new List<NclGuestWrite>();
        for (var index = 0; index < _regions.Length; index++)
        {
            var mine = _regions[index];
            var theirs = original._regions[index];
            if (mine.Start != theirs.Start || mine.Bytes.Length != theirs.Bytes.Length)
            {
                throw new ArgumentException("Images must share one region layout.", nameof(original));
            }

            var offset = 0;
            while (offset < mine.Bytes.Length)
            {
                if (mine.Bytes[offset] == theirs.Bytes[offset])
                {
                    offset++;
                    continue;
                }

                var runStart = offset;
                while (offset < mine.Bytes.Length && mine.Bytes[offset] != theirs.Bytes[offset])
                {
                    offset++;
                }

                runs.Add(new NclGuestWrite(
                    checked((uint)(mine.Start + (ulong)runStart)),
                    mine.Bytes[runStart..offset],
                    true));
            }
        }

        return runs;
    }

    private sealed record Region(
        uint Start,
        ulong End,
        byte[] Bytes,
        NclGuestRegionClass Class);
}
