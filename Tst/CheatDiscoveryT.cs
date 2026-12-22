using System.Buffers.Binary;
using R3Config.Mdl;
using R3Config.Svc;
using R3Config.Svc.Discovery;

namespace R3Config.Tests;

internal static class CheatDiscoveryT
{
    public static void Run()
    {
        Scanner();
        Values();
        Pointers();
        PointerWindows();
        PointerOracle();
        PointerLimits();
        Instructions();
        Exports();
    }

    private static void Scanner()
    {
        foreach (var type in Enum.GetValues<MemoryValueType>())
        {
            var format = new MemoryScanFormat(type, 3);
            var width = format.Width;
            var data = new byte[width * 3];
            data[width * 2 - 1] = 7;
            var image = Image(0x1000, data);
            var expected = data.AsMemory(width, width);
            var result = MemoryScanner.First(image.TryRead, [new GuestScanRange(0x1000, (uint)data.Length)],
                format, new MemoryScanFilter(MemoryScanKind.Exact, expected), type == MemoryValueType.BytePattern ? 1 : width);
            Assert(result.Count == 1 && result.AddressAt(0) == 0x1000u + (uint)width &&
                   result.ValueAt(0).SequenceEqual(expected.Span), "Exact match and width for " + type);
        }

        var signed = new MemoryScanFormat(MemoryValueType.Signed16);
        var imageSigned = Image(0x1000, Convert.FromHexString("8000FFFF000000017FFF"));
        var between = MemoryScanner.First(imageSigned.TryRead, [new GuestScanRange(0x1000, 10)],
            signed, new MemoryScanFilter(MemoryScanKind.Between, Bytes("FFFF"), Bytes("0001")), 2);
        Assert(between.Count == 3 && between.AddressAt(0) == 0x1002, "Signed range is inclusive.");
        var less = MemoryScanner.First(imageSigned.TryRead, [new GuestScanRange(0x1000, 10)],
            signed, new MemoryScanFilter(MemoryScanKind.LessThan, Bytes("0000")), 2);
        Assert(less.Count == 2 && less.AddressAt(0) == 0x1000, "Int16 minimum compares below zero.");

        var unsigned = new MemoryScanFormat(MemoryValueType.Unsigned64);
        var extremes = Image(0x2000, Convert.FromHexString("8000000000000000FFFFFFFFFFFFFFFF"));
        var max = MemoryScanner.First(extremes.TryRead, [new GuestScanRange(0x2000, 16)], unsigned,
            new MemoryScanFilter(MemoryScanKind.GreaterThan, Bytes("8000000000000000")), 8);
        Assert(max.Count == 1 && max.AddressAt(0) == 0x2008, "UInt64 comparison keeps unsigned precision.");

        var floatFormat = new MemoryScanFormat(MemoryValueType.SinglePrecision);
        var floating = Image(0x3000, Convert.FromHexString("80000000000000007FC012343F800000"));
        var zero = MemoryScanner.First(floating.TryRead, [new GuestScanRange(0x3000, 16)], floatFormat,
            new MemoryScanFilter(MemoryScanKind.Exact, Bytes("00000000")), 4);
        Assert(zero.Count == 2, "Numeric zero compares equal across signs; NaN is unordered.");
        Throws<ArgumentException>(() => MemoryScanner.First(floating.TryRead, [new GuestScanRange(0x3000, 16)],
            floatFormat, new MemoryScanFilter(MemoryScanKind.Exact, Bytes("7FC01234")), 4));

        var blocks = new byte[MemoryScanner.ChunkBytes + 4];
        Convert.FromHexString("12345678").CopyTo(blocks, MemoryScanner.ChunkBytes - 2);
        var chunk = Image(0, blocks);
        var pattern = new MemoryScanFormat(MemoryValueType.BytePattern, 4);
        var blockResult = MemoryScanner.First(chunk.TryRead, [new GuestScanRange(0, (uint)blocks.Length)],
            pattern, new MemoryScanFilter(MemoryScanKind.Exact, Bytes("12345678")));
        Assert(blockResult.Count == 1 && blockResult.AddressAt(0) == MemoryScanner.ChunkBytes - 2,
            "One candidate crosses a scan block without being missed or counted twice.");

        var sparse = NclGuestImage.Create([Region(0x4000, [1, 2]), Region(0x4002, [3]), Region(0x4004, [5, 6])]);
        var sparseScan = MemoryScanner.First(sparse.TryRead, [new GuestScanRange(0x4000, 6)],
            new MemoryScanFormat(MemoryValueType.BytePattern, 3), new MemoryScanFilter(MemoryScanKind.Unknown));
        Assert(sparseScan.Count == 1 && sparseScan.Examined == 4 && sparseScan.Unread == 3 &&
               sparseScan.ValueAt(0).SequenceEqual(Bytes("010203").Span), "Holes cannot create byte-pattern matches.");
        var top = Image(uint.MaxValue, [0xA5]);
        var edge = MemoryScanner.First(top.TryRead, [new GuestScanRange(uint.MaxValue, 1)],
            new MemoryScanFormat(MemoryValueType.Unsigned8), new MemoryScanFilter(MemoryScanKind.Unknown));
        Assert(edge.Count == 1 && edge.AddressAt(0) == uint.MaxValue, "The final guest byte is addressable.");
        Throws<ArgumentException>(() => MemoryScanner.First(top.TryRead, [new GuestScanRange(uint.MaxValue, 2)],
            edge.Format, new MemoryScanFilter(MemoryScanKind.Unknown)));
        Throws<MemoryScanLimitException>(() => MemoryScanner.First(top.TryRead,
            [new GuestScanRange(0, MemoryScanner.MaxScanBytes + 1)], edge.Format, new MemoryScanFilter(MemoryScanKind.Unknown)));
        var crowded = Image(0, new byte[MemoryScanner.MaxCandidates + 1]);
        Throws<MemoryScanLimitException>(() => MemoryScanner.First(crowded.TryRead,
            [new GuestScanRange(0, MemoryScanner.MaxCandidates + 1)], edge.Format, new MemoryScanFilter(MemoryScanKind.Unknown)));

        using var cancel = new CancellationTokenSource();
        bool CancelDuringRead(uint address, Span<byte> value)
        {
            cancel.Cancel();
            return sparse.TryRead(address, value);
        }

        Throws<OperationCanceledException>(() => MemoryScanner.Next(CancelDuringRead, sparseScan,
            new MemoryScanFilter(MemoryScanKind.Unchanged), cancel.Token));
        Assert(sparseScan.Count == 1, "A failed scan keeps the previous results usable.");
        Console.WriteLine("G4 PASS: widths, signed/unsigned and IEEE ordering, sparse and chunk boundaries, caps and cancellation.");
    }

    private static void Values()
    {
        (string Name, uint Initial, uint Step, bool Decreasing, bool Mirror)[] cases =
        [
            ("ammunition", 30, 1, true, false), ("health", 100, 10, true, false),
            ("money", 10, 50, false, true), ("energy", 75, 3, true, false),
            ("timer", 60, 1, true, false), ("experience", 25, 8, false, false)
        ];
        foreach (var item in cases)
        {
            var first = Image(0x1000, Words(item.Initial, item.Initial, item.Initial, 0));
            var step = item.Decreasing ? item.Initial - item.Step : item.Initial + item.Step;
            var second = Image(0x1000, Words(step, step, item.Mirror ? step : item.Initial, 0));
            var third = Image(0x1000, Words(step, item.Mirror ? step : item.Initial, item.Mirror ? step : item.Initial, 1));
            var final = item.Decreasing ? step - item.Step : step + item.Step;
            var fourth = Image(0x1000, Words(final, item.Mirror ? final : item.Initial, item.Mirror ? final : item.Initial, 2));
            var trace = ValueDiscovery.Begin("boot", MemoryScanner.First(first.TryRead, [new GuestScanRange(0x1000, 16)],
                new MemoryScanFormat(MemoryValueType.Unsigned32), new MemoryScanFilter(MemoryScanKind.Unknown), 4));
            var change = new MemoryScanFilter(item.Decreasing ? MemoryScanKind.Decreased : MemoryScanKind.Increased);
            trace = trace.Refine("boot", 1, second.TryRead, change, DiscoveryObservation.ControlledChange);
            trace = trace.Refine("boot", 2, third.TryRead, new MemoryScanFilter(MemoryScanKind.Unchanged), DiscoveryObservation.UnchangedControl);
            trace = trace.Refine("boot", 3, fourth.TryRead, change, DiscoveryObservation.ControlledChange);
            Assert(trace.Assessment.Confidence == (item.Mirror ? ValueDiscoveryConfidence.MultipleCorrelatedAddresses : ValueDiscoveryConfidence.Located),
                "Controls must discriminate changing/mirrored addresses for " + item.Name);
            Assert(trace.Result.AddressAt(0) == 0x1000, "Actual fixture address survives: " + item.Name);
            Throws<ArgumentException>(() => trace.Refine("other boot", 4, fourth.TryRead, change, DiscoveryObservation.ControlledChange));
        }

        var initial = Image(0x1000, Words(0x3F800000, 0x40000000));
        var moved = Image(0x1004, Words(0x3F800000, 0x40400000));
        var old = MemoryScanner.First(initial.TryRead, [new GuestScanRange(0x1000, 8)],
            new MemoryScanFormat(MemoryValueType.SinglePrecision), new MemoryScanFilter(MemoryScanKind.Unknown), 4);
        var next = MemoryScanner.Next(moved.TryRead, old, new MemoryScanFilter(MemoryScanKind.Changed));
        Assert(next.Count == 1 && next.Unread == 1 && next.AddressAt(0) == 0x1004, "Relocated floating-point data with an unmapped candidate.");
        Console.WriteLine("G5 PASS: six controlled scenarios, mirrored values, dynamic allocation, SinglePrecision and boot rejection.");
    }

    private static void Pointers()
    {
        var first = NclGuestImage.Create([Region(0x1000, Words(0x2000, 0x2000)),
            Region(0x2000, Words(0x4000, 0x2004)), Region(0x4000, Words(0, 0, 77))]);
        var second = NclGuestImage.Create([Region(0x3000, Words(0x6000, 0x7000)),
            Region(0x6000, Words(0x7000)), Region(0x7000, Words(0, 0, 77))]);
        var chains = PointerDiscovery.Find(first.TryRead,
            [new GuestScanRange(0x1000, 8), new GuestScanRange(0x2000, 8)],
            new GuestScanRange(0x1000, 8), 0x4008, GuestPointerWidth.Bits32, new PointerWindow(0, 8), 2).Chains;
        Assert(chains.Count == 2 && chains.All(chain => chain.Offsets.SequenceEqual([0, 8])),
            "Resolve two bounded alternatives in the first boot.");
        var one = new PointerBoot("fixture build", "one", first.TryRead, new GuestScanRange(0x1000, 8), 0x4008);
        var two = new PointerBoot("fixture build", "two", second.TryRead, new GuestScanRange(0x3000, 8), 0x7008);
        Assert(chains.Count(chain => PointerDiscovery.ConfirmsAcrossBoots(chain, one, two)) == 1,
            "Only the relocated valid chain verifies across both boots.");
        Assert(!PointerDiscovery.ConfirmsAcrossBoots(chains[0], one, one), "The same boot cannot corroborate itself.");

        var cyclic = NclGuestImage.Create([Region(0x1000, Words(0x1000, 0x2000)), Region(0x4008, [1])]);
        Assert(!PointerDiscovery.TryResolve(cyclic.TryRead, one.Module, chains[0], out _),
            "A repeated pointer slot is a cycle, rather than a resolved chain.");
        var negativeOffset = NclGuestImage.Create([Region(0x1000, Words(0x4010)), Region(0x4008, [1])]);
        var negative = PointerDiscovery.Find(negativeOffset.TryRead, [new GuestScanRange(0x1000, 4)],
            new GuestScanRange(0x1000, 4), 0x4008, GuestPointerWidth.Bits32, new PointerWindow(-8, 0), 1).Chains;
        Assert(negative.Count == 1 && PointerDiscovery.TryResolve(negativeOffset.TryRead, one.Module, negative[0], out var resolved) &&
               resolved == 0x4008, "A signed negative offset remains exact during search and validation.");
        Assert(!PointerDiscovery.TryResolve(negativeOffset.TryRead, new GuestScanRange(0x1001, 4), negative[0], out _),
            "Relocation must keep pointer slots aligned.");
        Throws<ArgumentOutOfRangeException>(() => PointerDiscovery.Find(first.TryRead,
            [new GuestScanRange(0x1000, 8)], one.Module, 0x4008, GuestPointerWidth.Bits32, default, PointerDiscovery.MaxDepth + 1));
        var invalid = NclGuestImage.Create([Region(0x1000, Convert.FromHexString("0000000100004008")),
            Region(0x4008, [1])]);
        Assert(PointerDiscovery.Find(invalid.TryRead, [new GuestScanRange(0x1000, 8)], new GuestScanRange(0x1000, 8),
            0x4008, GuestPointerWidth.Bits64, default, 1).Chains.Count == 0, "A 64-bit value cannot truncate to a guest pointer.");
        Console.WriteLine("G6 PASS: pointer width, offsets, alignment, depth, cycles, alternate roots, relocation and cross-boot identity.");
    }

    private static MemoryScanResult Slots(NclGuestImage image, params GuestScanRange[] ranges) =>
        MemoryScanner.First(image.TryRead, ranges, new MemoryScanFormat(MemoryValueType.Unsigned32),
            new MemoryScanFilter(MemoryScanKind.GreaterThan, new byte[4]), 4);

    private static void PointerWindows()
    {
        // module+8 -> object A; A+0x9C4 -> object B; the value is at B+0xEB1,
        // a byte at an odd address. The old search stopped at 0x7C.
        const uint Module = 0x1_0000, A = 0x2_0000, B = 0x3_0000, Value = B + 0xEB1;
        var a = new byte[0x1000];
        BinaryPrimitives.WriteUInt32BigEndian(a.AsSpan(0x9C4), B);
        var b = new byte[0x1000];
        b[0xEB1] = 99;
        var module = new GuestScanRange(Module, 16);
        GuestScanRange[] ranges = [module, new(A, 0x1000), new(B, 0x1000)];
        var boot = Slots(NclGuestImage.Create([Region(Module, Words(0, 0, A, 0)), Region(A, a), Region(B, b)]), ranges);
        PointerWindow near = new(0, 0x7C), wide = new(0, 0x1000);
        Assert(PointerDiscovery.Find(boot, module, Value, GuestPointerWidth.Bits32, [near], 5, []).Chains.Count == 0, "Outside a small window.");
        var found = PointerDiscovery.Find(boot, module, Value, GuestPointerWidth.Bits32, [near, wide], 5, []);
        Assert(found.Chains.Count == 1 && !found.Truncated && found.Held.Count == 0 && found.Chains[0].RootOffset == 8 &&
               found.Chains[0].Offsets.SequenceEqual([0x9C4, 0xEB1]), "The next window is tried, and a field may lie at any byte.");
        Assert(found.Bases.SequenceEqual([new PointerBase(0xEB1, 1)]), "The object that holds the value is named by its pointers.");

        // Another boot with its objects elsewhere: the known chain holds there
        // even when that boot's own search finds nothing; a wrong one does not.
        const uint A2 = 0x5_0000, B2 = 0x6_0000;
        var moved = new byte[0x1000];
        BinaryPrimitives.WriteUInt32BigEndian(moved.AsSpan(0x9C4), B2);
        var next = Slots(NclGuestImage.Create([Region(Module, Words(0, 0, A2, 0)), Region(A2, moved), Region(B2, b)]),
            module, new(A2, 0x1000), new(B2, 0x1000));
        var wrong = PointerDiscovery.Find(Slots(Image(Module, Words(Module + 8, 0, 1, 0)), module), module, Module + 8, GuestPointerWidth.Bits32, [near], 1, []).Chains;
        Assert(wrong.Count == 1, "A chain of another place.");
        var held = PointerDiscovery.Find(next, module, B2 + 0xEB1, GuestPointerWidth.Bits32, [near], 1, [.. wrong, .. found.Chains]);
        Assert(held.Chains.Count == 0 && held.Held.SequenceEqual(found.Chains), "A known chain is followed, not searched again.");

        // Objects without a fixed root still say where the value lies, the
        // most referenced place first.
        var loose = Slots(Image(A, Words(B + 4, B, B, B + 8)), new GuestScanRange(A, 16));
        var bases = PointerDiscovery.Find(loose, module, B + 0x10, GuestPointerWidth.Bits32, [near], 3, []);
        Assert(bases.Chains.Count == 0 && bases.Bases.SequenceEqual([new(0x10, 2), new(8, 1), new(0xC, 1)]), "Bases by references, then by distance.");
        Console.WriteLine("G6 PASS: offset windows, odd fields, chains followed in another boot, and object bases.");
    }

    // Every chain of small random memories against a direct recursive search.
    private static void PointerOracle()
    {
        const uint Start = 0x1000;
        var compared = 0;
        var chains = 0;
        var deep = 0;
        for (var seed = 0; seed < 2000; seed++)
        {
            var random = new Random(seed);
            var words = new uint[24];
            for (var index = 0; index < words.Length; index++)
            {
                // Mostly aligned, so chains go on through other pointers; one in four leads to an odd field.
                words[index] = random.Next(3) == 0 ? 0 : Start + (uint)((random.Next(words.Length) * 4) + (random.Next(4) == 0 ? random.Next(1, 4) : 0));
            }

            var module = new GuestScanRange(Start, (uint)(4 * random.Next(1, 5)));
            var target = Start + (uint)random.Next(16, words.Length * 4);
            var window = new PointerWindow(-random.Next(0, 3) * 4, random.Next(0, 24));
            var depth = random.Next(1, 4);
            var found = PointerDiscovery.Find(
                Slots(Image(Start, Words(words)), new GuestScanRange(Start, (uint)words.Length * 4)), module, target, GuestPointerWidth.Bits32, [window], depth, []);
            var expected = new HashSet<string>(StringComparer.Ordinal);
            Walk(target, [target], []);
            var actual = found.Chains.Select(chain => $"{chain.RootOffset}:{string.Join(',', chain.Offsets)}").ToArray();
            Assert(actual.Distinct().Count() == actual.Length && actual.All(expected.Contains), $"Seed {seed}: no chain twice and none invented.");
            Assert(found.Chains.Select(chain => chain.Offsets.Count).SequenceEqual(found.Chains.Select(chain => chain.Offsets.Count).Order()),
                $"Seed {seed}: shorter chains first.");
            if (!found.Truncated)
            {
                Assert(expected.SetEquals(actual), $"Seed {seed}: {actual.Length} of {expected.Count} chains.");
                compared++;
                chains += actual.Length;
                deep += found.Chains.Count(chain => chain.Offsets.Count > 1);
            }

            var kept = PointerDiscovery.Find(
                Slots(Image(Start, Words(words)), new GuestScanRange(Start, (uint)words.Length * 4)), module, target, GuestPointerWidth.Bits32, [window], depth, found.Chains);
            Assert(kept.Held.SequenceEqual(found.Chains), $"Seed {seed}: each chain leads to the target.");

            void Walk(uint destination, uint[] path, int[] offsets)
            {
                for (var index = 0; index < words.Length; index++)
                {
                    var slot = Start + (uint)(index * 4);
                    var offset = (long)destination - words[index];
                    if (words[index] == 0 || offset < window.Min || offset > window.Max || path.Contains(slot) ||
                        (offsets.Length > 0 && words[index] % 4 != 0))
                    {
                        continue;
                    }

                    int[] next = [(int)offset, .. offsets];
                    if (slot + 4 <= module.End)
                    {
                        expected.Add($"{slot - Start}:{string.Join(',', next)}");
                    }
                    else if (next.Length < depth)
                    {
                        Walk(slot, [.. path, slot], next);
                    }
                }
            }
        }

        Assert(compared > 1000 && chains > 1000 && deep > 500, $"The comparison must cover real chains: {compared} memories, {chains} chains, {deep} through other pointers.");
        Console.WriteLine($"G6 PASS: {compared} of 2000 random memories give exactly the {chains} chains of a direct search, {deep} of them through other pointers.");
    }

    // A popular object must not end the search with an error, as it once did.
    private static void PointerLimits()
    {
        const uint Module = 0x1_0000, Heap = 0x10_0000, Value = 0x80_0010;
        var pointers = new byte[0x1_0000];
        for (var at = 0; at < pointers.Length; at += 4)
        {
            BinaryPrimitives.WriteUInt32BigEndian(pointers.AsSpan(at), Value - 0x10);
        }

        var module = new GuestScanRange(Module, 0x4000);
        var roots = pointers.AsSpan(0, (int)module.Length).ToArray();
        var slots = Slots(NclGuestImage.Create([Region(Module, roots), Region(Heap, pointers)]), module, new(Heap, (uint)pointers.Length));
        var found = PointerDiscovery.Find(slots, module, Value, GuestPointerWidth.Bits32, [new PointerWindow(0, 0x1000)], 5, []);
        Assert(found.Truncated && found.Chains.Count == PointerDiscovery.MaxChains && found.Chains.All(chain => chain.Offsets.SequenceEqual([0x10])) &&
               found.Bases.SequenceEqual([new PointerBase(0x10, (int)((module.Length + pointers.Length) / 4))]),
            $"The limit is reported beside what was found: {found.Chains.Count}.");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Throws<OperationCanceledException>(() => PointerDiscovery.Find(
            slots, module, Value, GuestPointerWidth.Bits32, [new PointerWindow(0, 0x1000)], 5, [], cancelled.Token));
        Throws<ArgumentException>(() => PointerDiscovery.Find(slots, module, Value, GuestPointerWidth.Bits32, [new PointerWindow(4, 0)], 5, []));
        Throws<ArgumentException>(() => PointerDiscovery.Find(slots, module, Value, GuestPointerWidth.Bits32, [], 5, []));
        Console.WriteLine("G6 PASS: search limits are reported, not thrown.");
    }

    private static void Instructions()
    {
        var load = PpuDecoder.Decode(0x1000, Bytes("8064FFFC").Span);
        Assert(load.Kind == PpuInstructionKind.Load && load.Displacement == -4 &&
               load.DataRegister == 3 && load.BaseRegister == 4 && load.AccessWidth == 4, "Decode lwz operands.");
        var registers = new ulong[32];
        registers[4] = 0x2040;
        Assert(load.TryGuestAddress(registers, out var address) && address == 0x203C, "Compute a signed effective address.");
        Assert(PpuDecoder.Decode(0x1000, Bytes("9060000C").Span).TryGuestAddress(registers, out address) &&
               address == 12, "RA=0 uses a zero base.");
        var branch = PpuDecoder.Decode(0x1000, Bytes("4182FFFC").Span).Successors();
        Assert(branch.BranchTarget == 0x0FFC && branch.FallThrough == 0x1004, "Conditional back branch.");
        Assert(PpuDecoder.Decode(0x1000, Bytes("4E800021").Span).Successors() == new PpuSuccessors(null, null, 0x1004, true),
            "Link register target remains indirect and a linked branch sets LR.");
        var loadDouble = PpuDecoder.Decode(0x1000, Bytes("E864FFFC").Span);
        Assert(loadDouble.Kind == PpuInstructionKind.Load && loadDouble.AccessWidth == 8 &&
               loadDouble.Displacement == -4, "DS-form displacement keeps its sign and alignment.");
        Assert(PpuDecoder.Decode(0x1000, Bytes("F8640002").Span).Kind == PpuInstructionKind.Unknown,
            "Reserved DS-form encodings cannot be classified as stores.");
        Assert(PpuDecoder.Decode(0x1000, Bytes("48000012").Span).Successors().BranchTarget == 0x10,
            "An absolute branch uses the encoded address.");
        Throws<ArgumentException>(() => PpuDecoder.Decode(0x1002, Bytes("9060000C").Span));
        var code = Image(0x1000, Convert.FromHexString("48000008000000004BFFFFF8"));
        Assert(PpuControlFlow.Trace(code.TryRead, new GuestScanRange(0x1000, 12), 0x1000)
            .Select(instruction => instruction.Address).SequenceEqual([0x1000u, 0x1008u]), "A branch cycle terminates.");
        Console.WriteLine("G7 PASS: PPU operands, signed addresses, branch successors, alignment and cyclic control flow.");
    }

    private static void Exports()
    {
        var game = new CheatGameIdentity("BLUS30001", "01.00", new string('a', 40), new string('b', 64));
        var runKey = "BLUS30001-PPU-" + game.PpuHash;
        var domain = new NclAddressDomain(runKey, 0x10000, 0x1000, 0x10000);
        var before = new CheatObservation(game, "one", 0x10010, Bytes("01020304"), Bytes("04030201"), domain,
            SnapshotId: new string('1', 64));
        var after = before with { Session = "two", SnapshotId = new string('2', 64) };
        var draft = new CheatDraft("Fixture patch", "Fixture game", CheatOperation.FixedAddressReplacement,
            game, before.Address, before.After, before, after);
        var proven = CheatExport.Preview(draft);
        Assert(proven.Status == CheatEvidenceStatus.StaticPatchEligible && proven.Ncl is not null &&
               proven.RpcS3Yaml is not null && proven.Evidence.Contains("Synthetic", StringComparison.Ordinal),
            "Synthetic evidence and a file-backed domain allow round-tripped previews.");
        var parsed = NclParser.ReadText(proven.Ncl!, dialect: NclDialect.ArtemisPs3);
        Assert(NclStaticLowerer.Lower(parsed.Cheats[0]).Writes.Single().Bytes.SequenceEqual(before.After.ToArray()),
            "Re-import preserves the exact guest bytes.");
        Assert(CheatExport.Preview(draft with { Second = before }).RpcS3Yaml is null, "A repeated boot cannot emit a patch.");
        Assert(CheatExport.Preview(draft with { Second = after with { Game = game with { AppVersion = "02.00" } } }).Ncl is null,
            "A mismatched APP_VER cannot emit a cheat.");
        Assert(CheatExport.Preview(draft with { Second = after with { FileBackedDomain = null } }).Status ==
               CheatEvidenceStatus.CrossSessionVerified, "YAML requires a common file-backed address domain.");
        Assert(CheatExport.Preview(draft with { Operation = CheatOperation.PointerChain }).Status ==
               CheatEvidenceStatus.RuntimeExecutionRequired, "Pointers are evidence-only exports.");
        Console.WriteLine("G8 PASS: NCL/YAML round trips, identity, distinct boot evidence, domain and runtime restrictions.");
        ExportProvenance(draft, before, after);
    }

    // G15.3: provenance and verification scope stay bound to every exported
    // text, a detached copy can be matched to its evidence, and field or
    // mismatched provenance never produces NCL or YAML.
    private static void ExportProvenance(CheatDraft draft, CheatObservation before, CheatObservation after)
    {
        var proven = CheatExport.Preview(draft);
        var marker = "provenance SyntheticFixture binding " + proven.Binding;
        Assert(proven.Provenance == CheatProvenance.SyntheticFixture && proven.Experimental &&
               proven.Binding.Length == 64 && proven.Evidence.Contains(proven.Binding, StringComparison.Ordinal) &&
               proven.Evidence.Contains("not verified on a real game", StringComparison.Ordinal),
            "The evidence record names its provenance, experimental scope and binding.");
        var ncl = proven.Ncl ?? throw new InvalidOperationException("The eligible preview has no NCL.");
        var patch = proven.RpcS3Yaml ?? throw new InvalidOperationException("The eligible preview has no YAML.");
        Assert(ncl.Contains(marker, StringComparison.Ordinal) &&
               patch.StartsWith("# R3Config Cheat Discovery export.", StringComparison.Ordinal) &&
               patch.Contains(marker, StringComparison.Ordinal),
            "Both detached texts carry the provenance and the binding.");
        Assert(CheatExport.BelongsTo(ncl, proven) && CheatExport.BelongsTo(patch, proven),
            "Each exported text belongs to its own preview.");

        // Round trip with the marker: NCL re-import and YAML structure.
        var parsed = NclParser.ReadText(ncl, dialect: NclDialect.ArtemisPs3);
        Assert(!parsed.HasErr && parsed.Cheats.Count == 1 &&
               NclStaticLowerer.Lower(parsed.Cheats[0]).Writes.Single().Bytes.SequenceEqual(before.After.ToArray()),
            "The marked NCL still re-imports to the exact guest bytes.");
        var yaml = new YamlDotNet.RepresentationModel.YamlStream();
        yaml.Load(new System.IO.StringReader(patch));
        var root = (YamlDotNet.RepresentationModel.YamlMappingNode)yaml.Documents.Single().RootNode;
        Assert(root.Children.Keys.OfType<YamlDotNet.RepresentationModel.YamlScalarNode>().Any(key => key.Value == "Version"),
            "The provenance header is a YAML comment; the patch document is unchanged.");

        // A detached copy of another preview, or a text with its marker
        // removed, does not belong to this evidence.
        var other = CheatExport.Preview(draft with { Second = after with { Session = "three", SnapshotId = new string('3', 64) } });
        Assert(other.Binding != proven.Binding && other.RpcS3Yaml is not null &&
               !CheatExport.BelongsTo(other.RpcS3Yaml, proven) && !CheatExport.BelongsTo(patch, other),
            "A copied export from another session pair is rejected as mismatched provenance.");
        Assert(!CheatExport.BelongsTo(patch.Replace(marker, string.Empty, StringComparison.Ordinal), proven),
            "An export stripped of its marker is no longer bound to the evidence.");

        // Field observations have no approved snapshot and identity bridge.
        var field = CheatExport.Preview(draft with
        {
            Provenance = CheatProvenance.Field,
            First = before with { Provenance = CheatProvenance.Field },
            Second = after with { Provenance = CheatProvenance.Field }
        });
        Assert(field.Status == CheatEvidenceStatus.Located && field.Ncl is null && field.RpcS3Yaml is null &&
               field.Provenance == CheatProvenance.Field && field.Evidence.Contains("\"Field\"", StringComparison.Ordinal),
            "Field provenance is recorded but never exported.");

        // A synthetic draft fed one field observation is insufficient evidence.
        var mixed = CheatExport.Preview(draft with { Second = after with { Provenance = CheatProvenance.Field } });
        Assert(mixed.Status == CheatEvidenceStatus.SessionBound && mixed.Ncl is null && mixed.RpcS3Yaml is null,
            "Mismatched observation provenance never reaches cross-session verification.");
        Assert(CheatExport.Preview(draft with { Second = before }).RpcS3Yaml is null &&
               CheatExport.Preview(draft with { First = null }).Ncl is null,
            "Repeated or missing sessions remain insufficient.");
        Console.WriteLine("G15.3 PASS: export provenance binding, detached-copy checks, field and mismatched provenance withheld.");
        BindingCompleteness(draft, before, after);
    }

    // Every claim of the preview is bound: changing any one of them gives
    // another binding, and the earlier preview is no longer current.
    private static void BindingCompleteness(CheatDraft draft, CheatObservation before, CheatObservation after)
    {
        var proven = CheatExport.Preview(draft);
        Assert(CheatExport.IsCurrent(proven, draft), "An unchanged draft keeps its preview current.");
        var domain = before.FileBackedDomain!;
        var shifted = domain with { PatchAddressStart = domain.PatchAddressStart + 0x1000 };
        var source = Bytes("0A0B0C0D");
        (string Claim, CheatDraft Draft)[] changes =
        [
            ("name", draft with { Name = "Another name" }),
            ("title", draft with { GameTitle = "Another title" }),
            ("address domain", draft with
            {
                First = before with { FileBackedDomain = shifted },
                Second = after with { FileBackedDomain = shifted }
            }),
            ("source bytes", draft with { First = before with { Before = source }, Second = after with { Before = source } }),
            ("first snapshot", draft with { First = before with { SnapshotId = new string('4', 64) } }),
            ("second snapshot", draft with { Second = after with { SnapshotId = new string('5', 64) } }),
            ("second session", draft with { Second = after with { Session = "four" } })
        ];
        foreach (var (claim, changed) in changes)
        {
            var preview = CheatExport.Preview(changed);
            Assert(preview.Status == CheatEvidenceStatus.StaticPatchEligible && preview.Binding != proven.Binding,
                "The binding must cover the " + claim + ".");
            Assert(!CheatExport.IsCurrent(proven, changed) && !CheatExport.BelongsTo(preview.Ncl!, proven) &&
                   !CheatExport.BelongsTo(proven.RpcS3Yaml!, preview),
                "A preview made before its " + claim + " changed is stale.");
        }

        // Incomplete or shared snapshot identity never confirms two sessions.
        Assert(CheatExport.Preview(draft with { First = before with { SnapshotId = string.Empty } }).Ncl is null,
            "An observation that names no snapshot is incomplete.");
        Assert(CheatExport.Preview(draft with { Second = after with { SnapshotId = before.SnapshotId } }).Status ==
               CheatEvidenceStatus.SessionBound, "One pair of snapshots cannot stand for two sessions.");
        Assert(!CheatExport.IsCurrent(proven with { Ncl = proven.Ncl + " " }, draft) &&
               !CheatExport.IsCurrent(proven with { Status = CheatEvidenceStatus.CrossSessionVerified }, draft),
            "An edited preview is not current.");
        Assert(proven.Evidence.Contains(CheatExport.Contract, StringComparison.Ordinal) &&
               proven.Evidence.Contains("01020304", StringComparison.Ordinal) &&
               proven.Evidence.Contains("04030201", StringComparison.Ordinal) &&
               proven.Evidence.Contains(before.SnapshotId, StringComparison.Ordinal),
            "The evidence record names the contract, the bytes and the snapshots it binds.");
        Console.WriteLine("A3 PASS: every export claim is bound; stale, edited and incomplete evidence is rejected.");
    }

    private static ReadOnlyMemory<byte> Bytes(string hex) => Convert.FromHexString(hex);

    private static byte[] Words(params uint[] words)
    {
        var data = new byte[words.Length * 4];
        for (var index = 0; index < words.Length; index++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(index * 4), words[index]);
        }

        return data;
    }

    private static NclGuestImage Image(uint address, byte[] bytes) => NclGuestImage.Create([Region(address, bytes)]);

    private static NclGuestRegion Region(uint address, byte[] bytes) =>
        new(address, bytes, NclGuestRegionClass.StableMutable);

    private static void Throws<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }

        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
