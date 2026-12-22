using System.Buffers.Binary;
using System.Numerics;
using FsCheck;
using FsCheck.Fluent;
using R3Config.Svc.Discovery;

namespace R3Config.Tests;

// The sweep over any amount of memory and the way it stores its results. The
// storage is compared with the one of a single scan and with a plain search
// that shares no code with either.
internal static partial class GuestSweepT
{
    private const uint Page = CandidatePage.Size;

    public static void Run()
    {
        Storage();
        StorageProperty();
        StorageSize();
        Plans();
        PlanProperty();
        Task.Run(Sessions).GetAwaiter().GetResult();
        Console.WriteLine("P1 sweep PASS: storage equivalence, batch borders, plans, map changes, session loss, cancellation, budget, coverage and pointers.");
    }

    // ---- storage ------------------------------------------------------------

    // Every type and filter, over runs that start and end off a page, with
    // repeated values, zeros and a hole.
    private static void Storage()
    {
        var random = new Random(20261217);
        GuestScanRange[] runs = [new(0x1000_0FF3, 0x2A11), new(0x1000_5000, 0x3000), new(0x2000_0000, 0x10), new(0xBFFF_E001, 0x1FFF)];
        foreach (var type in Enum.GetValues<MemoryValueType>())
        {
            var format = new MemoryScanFormat(type, type == MemoryValueType.BytePattern ? 5 : 0);
            foreach (var stride in new[] { 1, 2, 4, 8, 16, 64 })
            {
                foreach (var first in Filters(format, random, next: false))
                {
                    var memory = new Memory(runs, random, hole: new GuestScanRange(0x1000_6000, 0x800));
                    var (paged, flat, plain) = First(memory, runs, format, first, stride);
                    Same(paged, flat, plain, $"{type} stride {stride} first {first.Kind}");
                    var change = Filters(format, random, next: true);
                    for (var step = 0; step < 3; step++)
                    {
                        memory.Change(random, step);
                        var filter = change[random.Next(change.Length)];
                        (paged, flat, plain) = Next(memory, runs, paged, flat, plain, filter);
                        Same(paged, flat, plain, $"{type} stride {stride} {first.Kind} step {step} {filter.Kind}");
                    }
                }
            }
        }
    }

    private static void StorageProperty()
    {
        var cases = Gen.Choose(0, int.MaxValue - 1);
        GuestMemoryMapT.Property(GuestMemoryMapT.Seed(), "a sweep finds what a plain search finds", Prop.ForAll(Arb.From(cases), seed =>
        {
            // One number names the whole case, so a failure can be replayed.
            var random = new Random(seed);
            var types = Enum.GetValues<MemoryValueType>();
            var format = new MemoryScanFormat(types[random.Next(types.Length)], random.Next(1, 65));
            var stride = 1 << random.Next(0, 7);
            var runs = new List<GuestScanRange>();
            ulong at = (uint)random.Next(1, 0x5000);
            for (var index = random.Next(1, 7); index > 0; index--)
            {
                var length = (uint)random.Next(1, 0x3800);
                runs.Add(new GuestScanRange((uint)at, length));
                at += length + (uint)random.Next(1, 0x3000);
            }

            var memory = new Memory(runs, random, new GuestScanRange(runs[^1].Start, (uint)random.Next(0, 0x900)));
            var filters = Filters(format, random, next: false);
            var (paged, flat, plain) = First(memory, runs, format, filters[random.Next(filters.Length)], stride, random.Next(0x3000, 0x9000), random.Next(1, 5));
            Same(paged, flat, plain, "first, case " + seed);
            filters = Filters(format, random, next: true);
            for (var step = 0; step < 4; step++)
            {
                memory.Change(random, random.Next(4));
                (paged, flat, plain) = Next(memory, runs, paged, flat, plain, filters[random.Next(filters.Length)]);
                Same(paged, flat, plain, "step " + step + ", case " + seed);
            }

            return true;
        }), 400);
    }

    // The sweep's storage: scanned batch by batch, in parts of any size.
    private static (MemoryScanResult Paged, MemoryScanResult Flat, List<(uint Address, byte[] Value)> Plain) First(
        Memory memory, IReadOnlyList<GuestScanRange> runs, MemoryScanFormat format, MemoryScanFilter filter, int stride,
        int maxBytes = 0x3000, int maxRanges = 3)
    {
        var matches = new PagedMatches(format.Width, stride, _ => { });
        foreach (var batch in GuestSweepPlan.First(runs, Math.Max(0, format.Width - stride), maxBytes, maxRanges))
        {
            Assert(batch.Sum(range => (long)range.Length) <= maxBytes && batch.Count <= maxRanges, "A batch keeps its limits.");
            MemoryScanner.First(memory.Batch(batch), batch, format, filter, stride, matches, CancellationToken.None);
        }

        var plain = new List<(uint, byte[])>();
        foreach (var run in runs)
        {
            for (var address = (run.Start + (ulong)stride - 1) / (ulong)stride * (ulong)stride; address + (ulong)format.Width <= run.End; address += (ulong)stride)
            {
                if (memory.Read((uint)address, format.Width) is { } value && Matches(format, filter, value, null))
                {
                    plain.Add(((uint)address, value));
                }
            }
        }

        return (matches.Finish(format, [], null), MemoryScanner.First(memory.TryRead, runs, format, filter, stride), plain);
    }

    private static (MemoryScanResult Paged, MemoryScanResult Flat, List<(uint Address, byte[] Value)> Plain) Next(
        Memory memory, IReadOnlyList<GuestScanRange> runs, MemoryScanResult paged, MemoryScanResult flat, List<(uint Address, byte[] Value)> plain,
        MemoryScanFilter filter)
    {
        var format = paged.Format;
        var before = Enumerable.Range(0, paged.Count).Select(index => (paged.AddressAt(index), paged.ValueAt(index).ToArray())).ToArray();
        var candidates = (PagedCandidates)paged.Candidates;
        var matches = new PagedMatches(format.Width, candidates.Stride, _ => { });
        foreach (var batch in GuestSweepPlan.Next(candidates.Pages, runs))
        {
            var read = memory.Batch(batch.Ranges);
            foreach (var page in batch.Pages)
            {
                MemoryScanner.Next(read, page, format, filter, matches, CancellationToken.None);
            }
        }

        var next = new List<(uint, byte[])>();
        foreach (var (address, old) in plain)
        {
            if (memory.Read(address, format.Width) is { } value && Matches(format, filter, value, old))
            {
                next.Add((address, value));
            }
        }

        var result = matches.Finish(format, [], paged.Key);
        Assert(before.Select((item, index) => paged.AddressAt(index) == item.Item1 && paged.ValueAt(index).SequenceEqual(item.Item2)).All(same => same),
            "A refinement never changes the result it came from.");
        return (result, MemoryScanner.Next(memory.TryRead, flat, filter), next);
    }

    private static void Same(MemoryScanResult paged, MemoryScanResult flat, List<(uint Address, byte[] Value)> plain, string what)
    {
        Assert(paged.Count == plain.Count && flat.Count == plain.Count,
            $"{what}: {paged.Count} in pages, {flat.Count} side by side, {plain.Count} by plain search.");
        Assert(paged.Unread == flat.Unread && paged.Examined == flat.Examined, $"{what}: examined {paged.Examined}/{flat.Examined}, unread {paged.Unread}/{flat.Unread}.");
        for (var index = 0; index < plain.Count; index++)
        {
            Assert(paged.AddressAt(index) == plain[index].Address && paged.ValueAt(index).SequenceEqual(plain[index].Value) &&
                   flat.AddressAt(index) == plain[index].Address && flat.ValueAt(index).SequenceEqual(plain[index].Value),
                $"{what}: candidate {index} at 0x{plain[index].Address:X8} is 0x{paged.AddressAt(index):X8} in pages.");
        }
    }

    private static MemoryScanFilter[] Filters(MemoryScanFormat format, Random random, bool next)
    {
        var low = Operand(format, random);
        var high = Operand(format, random);
        if (format.Type != MemoryValueType.BytePattern && Number(format.Type, low) is { } left && Number(format.Type, high) is { } right && left > right)
        {
            (low, high) = (high, low);
        }

        MemoryScanFilter[] basic = [new(MemoryScanKind.Exact, low)];
        MemoryScanFilter[] ordered = [new(MemoryScanKind.GreaterThan, low), new(MemoryScanKind.LessThan, high), new(MemoryScanKind.Between, low, high)];
        MemoryScanFilter[] refining = [new(MemoryScanKind.Changed), new(MemoryScanKind.Unchanged)];
        MemoryScanFilter[] moved = [new(MemoryScanKind.Increased), new(MemoryScanKind.Decreased)];
        var pattern = format.Type == MemoryValueType.BytePattern;
        return (next, pattern) switch
        {
            (false, false) => [new(MemoryScanKind.Unknown), .. basic, .. ordered],
            (false, true) => [new(MemoryScanKind.Unknown), .. basic],
            (true, false) => [.. basic, .. ordered, .. refining, .. moved, .. refining],
            _ => [.. basic, .. refining]
        };
    }

    // Small values, so that memory holds the operand many times.
    private static byte[] Operand(MemoryScanFormat format, Random random)
    {
        var bytes = new byte[format.Width];
        if (format.Type == MemoryValueType.SinglePrecision)
        {
            BinaryPrimitives.WriteSingleBigEndian(bytes, random.Next(-3, 4));
        }
        else if (format.Type == MemoryValueType.DoublePrecision)
        {
            BinaryPrimitives.WriteDoubleBigEndian(bytes, random.Next(-3, 4));
        }
        else if (random.Next(3) > 0)
        {
            bytes[^1] = (byte)random.Next(0, 3);
        }

        return bytes;
    }

    // The meaning of a filter, written again from its description.
    private static bool Matches(MemoryScanFormat format, MemoryScanFilter filter, byte[] value, byte[]? previous)
    {
        var pattern = format.Type == MemoryValueType.BytePattern;
        bool Holds(byte[] other, Func<int, bool> wanted)
        {
            if (pattern)
            {
                return wanted(value.SequenceEqual(other) ? 0 : 1);
            }

            return Number(format.Type, value) is { } left && Number(format.Type, other) is { } right && wanted(left.CompareTo(right));
        }

        var low = filter.Value.ToArray();
        var high = filter.Upper.ToArray();
        return filter.Kind switch
        {
            MemoryScanKind.Unknown => true,
            MemoryScanKind.Exact => Holds(low, order => order == 0),
            MemoryScanKind.Changed => !value.SequenceEqual(previous!),
            MemoryScanKind.Unchanged => value.SequenceEqual(previous!),
            MemoryScanKind.Increased => Holds(previous!, order => order > 0),
            MemoryScanKind.Decreased => Holds(previous!, order => order < 0),
            MemoryScanKind.GreaterThan => Holds(low, order => order > 0),
            MemoryScanKind.LessThan => Holds(low, order => order < 0),
            MemoryScanKind.Between => Holds(low, order => order >= 0) && Holds(high, order => order <= 0),
            _ => throw new InvalidOperationException()
        };
    }

    // Every number type as an exact fraction over 2^1074, or null for NaN.
    // Infinity lies beyond every finite value.
    private static BigInteger? Number(MemoryValueType type, byte[] bytes) => type switch
    {
        MemoryValueType.Unsigned8 or MemoryValueType.Unsigned16 or MemoryValueType.Unsigned32 or MemoryValueType.Unsigned64 =>
            new BigInteger(bytes, isUnsigned: true, isBigEndian: true),
        MemoryValueType.Signed8 or MemoryValueType.Signed16 or MemoryValueType.Signed32 or MemoryValueType.Signed64 =>
            new BigInteger(bytes, isUnsigned: false, isBigEndian: true),
        MemoryValueType.SinglePrecision => Real(BinaryPrimitives.ReadSingleBigEndian(bytes)),
        MemoryValueType.DoublePrecision => Real(BinaryPrimitives.ReadDoubleBigEndian(bytes)),
        _ => throw new InvalidOperationException()
    };

    private static BigInteger? Real(double value)
    {
        if (double.IsNaN(value))
        {
            return null;
        }

        if (double.IsInfinity(value))
        {
            return (value > 0 ? BigInteger.One : BigInteger.MinusOne) << 3000;
        }

        var bits = BitConverter.DoubleToInt64Bits(value);
        var exponent = (int)((bits >> 52) & 0x7FF);
        var fraction = bits & 0xF_FFFF_FFFF_FFFF;
        var size = exponent == 0 ? new BigInteger(fraction) : new BigInteger(fraction | (1L << 52)) << (exponent - 1);
        return value < 0 ? -size : size;
    }

    // What a result costs: the reason for storing it page by page.
    private static void StorageSize()
    {
        const int Pages = 64;
        var run = new GuestScanRange(0x1000_0000, Pages * Page);
        var memory = new Memory([run], new Random(1), default);
        var format = new MemoryScanFormat(MemoryValueType.Unsigned32);
        var (unknown, flat, _) = First(memory, [run], format, new MemoryScanFilter(MemoryScanKind.Unknown), 4);
        Assert(unknown.Count == Pages * 1024 && unknown.Bytes <= run.Length * 105L / 100 && flat.Bytes == run.Length * 2L,
            $"An unknown value costs the memory itself and a little more: {unknown.Bytes} of {run.Length}, side by side {flat.Bytes}.");

        // Nothing changed: the second result shares every page.
        long reserved = 0;
        var matches = new PagedMatches(4, 4, bytes => reserved += bytes);
        foreach (var page in ((PagedCandidates)unknown.Candidates).Pages)
        {
            MemoryScanner.Next(memory.TryRead, page, format, new MemoryScanFilter(MemoryScanKind.Unchanged), matches, CancellationToken.None);
        }

        Assert(matches.Finish(format, [], unknown.Key).Count == unknown.Count && reserved == 0, "Unchanged pages cost nothing again: " + reserved);

        // Few candidates cost what they are.
        var (few, _, _) = First(memory, [run], format, new MemoryScanFilter(MemoryScanKind.GreaterThan, new byte[] { 0xFE, 0, 0, 0 }), 4);
        Assert(few.Count >= 1 && few.Bytes <= few.Count * 170L && few.Bytes < run.Length / 10, $"{few.Count} candidates cost {few.Bytes} bytes.");
    }

    // ---- plans --------------------------------------------------------------

    private static void Plans()
    {
        const uint Limit = GuestSnapshotRules.MaxBytes;
        foreach (var size in new[] { Limit - Page, Limit, Limit + Page, 3 * Limit })
        {
            var plan = GuestSweepPlan.First([new GuestScanRange(0x1000_0000, size)], 0);
            Assert(plan.Count == (int)((size + Limit - 1) / Limit) && plan.All(batch => batch.Sum(range => (long)range.Length) <= Limit) &&
                   plan.SelectMany(batch => batch).Sum(range => (long)range.Length) == size, $"{size} bytes make {plan.Count} batches.");
        }

        var tails = GuestSweepPlan.First([new GuestScanRange(0x1000_0000, 2 * Limit)], 7);
        Assert(tails.Count == 3 && tails[0][0].End == tails[1][0].Start + 7UL, "A part reads the bytes a value needs from the next one.");
        var many = GuestSweepPlan.First([.. Enumerable.Range(0, 300).Select(index => new GuestScanRange(0x1000_0000 + ((uint)index * 0x2_0000), 0x1_0000))], 0);
        Assert(many.Count == 3 && many.All(batch => batch.Count <= GuestSnapshotRules.MaxRanges), "At most 128 ranges in a batch.");
        Assert(GuestSweepPlan.First([], 0).Count == 0 && GuestSweepPlan.Next([], []).Count == 0, "Nothing to read makes no batch.");

        var rest = new List<GuestScanRange>();
        GuestSweepPlan.Complement(new GuestScanRange(10, 90), [new(10, 5), new(20, 10), new(95, 5)], rest);
        Assert(rest.SequenceEqual([new GuestScanRange(15, 5), new GuestScanRange(30, 65)]), "What is left of a range.");
    }

    // A refinement reads every candidate that may be read, and nothing that
    // may not.
    private static void PlanProperty() => GuestMemoryMapT.Property(
        GuestMemoryMapT.Seed(), "a refinement plan covers its candidates and stays inside the map", Prop.ForAll(Arb.From(Gen.Choose(0, int.MaxValue - 1)), seed =>
        {
            var random = new Random(seed);
            var matches = new Collector(4, 4);
            var pages = new SortedSet<uint>();
            for (var index = random.Next(1, 600); index > 0; index--)
            {
                pages.Add((uint)random.Next(0x1000, 0x1000 + (random.Next(2) == 0 ? 700 : 200_000)));
            }

            foreach (var page in pages)
            {
                foreach (var slot in Enumerable.Range(0, random.Next(1, 4)).Select(_ => random.Next(1024)).Distinct().Order())
                {
                    matches.Keep((page * Page) + ((uint)slot * 4));
                }
            }

            var result = matches.Finish(new MemoryScanFormat(MemoryValueType.Unsigned32), [], null);
            var allowed = new List<GuestScanRange>();
            for (ulong at = 0x1000 * Page; at < 0x4000_0000;)
            {
                var length = (uint)random.Next(1, 9000) * Page;
                allowed.Add(new GuestScanRange((uint)at, length));
                at += length + (ulong)(random.Next(0, 3) * 50 * Page) + Page;
            }

            var candidates = (PagedCandidates)result.Candidates;
            var plan = GuestSweepPlan.Next(candidates.Pages, allowed);
            foreach (var batch in plan)
            {
                Assert(batch.Ranges.Count <= GuestSnapshotRules.MaxRanges && batch.Ranges.Sum(range => (long)range.Length) <= GuestSnapshotRules.MaxBytes,
                    "A refinement batch keeps its limits, case " + seed);
                Assert(batch.Ranges.Zip(batch.Ranges.Skip(1)).All(pair => pair.First.End <= pair.Second.Start), "Ranges ascend, case " + seed);
                Assert(batch.Ranges.All(range => allowed.Any(part => part.Start <= range.Start && range.End <= part.End)), "Only allowed memory is read, case " + seed);
                foreach (var page in batch.Pages)
                {
                    var cursor = 0;
                    while (page.Next(ref cursor) is >= 0 and var offset)
                    {
                        var address = page.Start + (uint)offset;
                        var may = allowed.Any(part => part.Start <= address && address + 4UL <= part.End);
                        Assert(may == batch.Ranges.Any(range => range.Start <= address && address + 4UL <= range.End),
                            $"0x{address:X} {(may ? "is" : "is not")} read, case {seed}");
                    }
                }
            }

            return plan.SelectMany(batch => batch.Pages).SequenceEqual(candidates.Pages);
        }), 150);

    private sealed class Collector(int width, int stride)
    {
        private readonly PagedMatches _matches = new(width, stride, _ => { });

        public void Keep(uint address) => _matches.Observe(
            address, new byte[4], default, new MemoryScanFormat(MemoryValueType.Unsigned32), new MemoryScanFilter(MemoryScanKind.Unknown));

        public MemoryScanResult Finish(MemoryScanFormat format, IReadOnlyList<GuestScanRange> gone, object? previous) => _matches.Finish(format, gone, previous);
    }

    // Guest memory made of runs, with one part that cannot be read.
    private sealed class Memory
    {
        private readonly (GuestScanRange Range, byte[] Bytes)[] _runs;
        private readonly GuestScanRange _hole;

        public Memory(IReadOnlyList<GuestScanRange> runs, Random random, GuestScanRange hole)
        {
            _hole = hole;
            _runs = [.. runs.Select(run => (run, new byte[run.Length]))];
            foreach (var (_, bytes) in _runs)
            {
                // Mostly small values and zeros, some noise.
                for (var index = 0; index < bytes.Length; index++)
                {
                    bytes[index] = random.Next(8) switch { 0 => (byte)random.Next(256), 1 or 2 => (byte)random.Next(3), _ => 0 };
                }
            }
        }

        // 0: nothing, 1: a little, 2: much, 3: everything.
        public void Change(Random random, int amount)
        {
            foreach (var (_, bytes) in _runs)
            {
                for (var index = 0; index < bytes.Length; index++)
                {
                    if (amount == 3 || (amount == 2 && random.Next(3) == 0) || (amount == 1 && random.Next(500) == 0))
                    {
                        bytes[index] = unchecked((byte)(bytes[index] + random.Next(1, 3)));
                    }
                }
            }
        }

        public bool TryRead(uint address, Span<byte> destination)
        {
            if (address < _hole.End && address + (ulong)destination.Length > _hole.Start)
            {
                return false;
            }

            foreach (var (range, bytes) in _runs)
            {
                if (address >= range.Start && address + (ulong)destination.Length <= range.End)
                {
                    bytes.AsSpan((int)(address - range.Start), destination.Length).CopyTo(destination);
                    return true;
                }
            }

            return false;
        }

        public byte[]? Read(uint address, int width)
        {
            var value = new byte[width];
            return TryRead(address, value) ? value : null;
        }

        // Only what one batch asked for.
        public GuestMemoryRead Batch(IReadOnlyList<GuestScanRange> batch) => (address, destination) =>
        {
            var end = address + (ulong)destination.Length;
            return batch.Any(range => range.Start <= address && end <= range.End) && TryRead(address, destination);
        };
    }

    private static void Assert(bool condition, string message) => TestAssert.Assert(condition, message);
}
