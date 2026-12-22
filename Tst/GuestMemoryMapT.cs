using System.Globalization;
using System.IO;
using FsCheck;
using FsCheck.Fluent;
using Microsoft.FSharp.Core;
using R3Config.Svc.Discovery;

namespace R3Config.Tests;

// The memory map of a boot: the life of an allocation, what a log that cannot
// be trusted does to it, and the incremental reader of the log itself. Every
// line is written as the RPCS3 source formats it; no game's addresses are used.
internal static class GuestMemoryMapT
{
    private const ulong DefaultSeed = 20261217UL;
    private const uint Page = 0x1_0000;
    private const uint Mega = 0x10_0000;
    internal static readonly DateTime Started = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly GuestScanRange Data = new(0x0100_0000, 0x3_0000);

    public static void Run()
    {
        Lifecycle();
        Reuse();
        Overlaps();
        Bounds();
        SharedMemory();
        Graphics();
        Recent();
        Untrusted();
        AgainstModel();
        var root = Path.Combine(Path.GetTempPath(), "R3MemoryMap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            LogReader(root).GetAwaiter().GetResult();
        }
        finally
        {
            Directory.Delete(root, true);
        }

        Console.WriteLine("P1 map PASS: allocation life, reuse, overlap, bounds, shared and graphics memory, broken logs, model and log reader.");
    }

    private static void Lifecycle()
    {
        var log = new Log();
        var empty = log.Map();
        Assert(empty.State == GuestMapState.StaticOnly && !empty.Exact && empty.Proposed.Single().Range == Data &&
               empty.Proposed[0].Kind == GuestRegionKind.Static, "Without allocations only the static data is proposed.");

        log.Allocate(0x1000_0000, 0x20_0000);
        log.Allocate(0x1020_0000, 0x10_0000);
        log.Allocate(0x3000_0000, 0x40_0000);
        var map = log.Map();
        Assert(map.State == GuestMapState.Current && map.Exact && map.Proposed.Count == 4 && map.ProposedBytes == 0x70_0000 + Data.Length,
            "Allocations are proposed with the static data.");
        Assert(map.Runs().SequenceEqual([Data, new(0x1000_0000, 0x30_0000), new(0x3000_0000, 0x40_0000)]),
            "Neighbouring allocations are searched as one run.");
        Assert(map.Proposed.Select(region => region.Id).Distinct().Count() == 4, "Every allocation has its own name.");

        log.Free(0x1020_0000);
        map = log.Map();
        Assert(map.Exact && map.Runs().SequenceEqual([Data, new(0x1000_0000, 0x20_0000), new(0x3000_0000, 0x40_0000)]), "Freed memory is withdrawn.");

        // A failed call never logs its result, so it changes nothing.
        log.Memory("sys_memory_allocate(size=0x100000, flags=0x400, alloc_addr=*0xd0000000)");
        Assert(log.Map().ProposedBytes == map.ProposedBytes, "An attempt is no allocation.");

        log.Memory("sys_memory_allocate_from_container(): Allocated 0x50000000 address (size=0x100000)");
        log.Vm("sys_vm_memory_map(): Found VM 0x60000000 area (vsize=0x2000000)");
        map = log.Map();
        Assert(map.Proposed.Any(region => region.Range == new GuestScanRange(0x5000_0000, 0x10_0000) && region.Kind == GuestRegionKind.Heap) &&
               map.Proposed.Any(region => region.Range == new GuestScanRange(0x6000_0000, 0x200_0000) && region.Kind == GuestRegionKind.Virtual),
            "Container and virtual memory are proposed too.");
        log.Vm("sys_vm_unmap(addr=0x60000000)");
        Assert(log.Map().Proposed.All(region => region.Kind != GuestRegionKind.Virtual), "Unmapped virtual memory is withdrawn.");
    }

    // The same addresses after a free are another allocation.
    private static void Reuse()
    {
        var log = new Log();
        log.Allocate(0x1000_0000, 0x20_0000);
        log.Allocate(0x2000_0000, 0x10_0000);
        var before = log.Map();
        log.Free(0x1000_0000);
        log.Allocate(0x1000_0000, 0x20_0000);
        var after = log.Map();
        Assert(before.Runs().SequenceEqual(after.Runs()), "The addresses look the same.");
        Assert(after.Keep(new GuestScanRange(0x1000_0000, 0x20_0000), before).Count == 0, "Reused addresses never continue an earlier result.");
        Assert(after.Keep(new GuestScanRange(0x2000_0000, 0x10_0000), before).Single() == new GuestScanRange(0x2000_0000, 0x10_0000),
            "Memory that stayed is kept.");
        Assert(after.Keep(new GuestScanRange(0x1FFF_0000, 0x2_0000), before).Single() == new GuestScanRange(0x2000_0000, 0x1_0000),
            "A range is clipped to what both maps propose.");

        // A smaller allocation at the same place.
        log.Free(0x2000_0000);
        log.Allocate(0x2000_0000, 0x1_0000);
        Assert(log.Map().Proposed[^1].Range == new GuestScanRange(0x2000_0000, 0x1_0000), "The new size counts.");
    }

    private static void Overlaps()
    {
        foreach (var (start, size) in new[] { (0x1000_0000u, 0x10_0000u), (0x1008_0000u, 0x10_0000u), (0x0FFF_0000u, 0x2_0000u), (0x1001_0000u, 0x1_0000u) })
        {
            var log = new Log();
            log.Allocate(0x1000_0000, 0x10_0000);
            log.Allocate(start, size);
            OnlyStatic(log, $"An allocation at 0x{start:X} over a live one");
        }

        var touching = new Log();
        touching.Allocate(0x1000_0000, 0x10_0000);
        touching.Allocate(0x1010_0000, 0x10_0000);
        touching.Allocate(0x0FFF_0000, 0x1_0000);
        Assert(touching.Map().State == GuestMapState.Current && touching.Map().Runs().Count == 2, "Allocations may touch.");

        var inData = new Log();
        inData.Allocate(Data.Start, 0x1_0000);
        OnlyStatic(inData, "An allocation inside the executable's data");
    }

    private static void Bounds()
    {
        foreach (var (start, size) in new[]
                 {
                     (0x1000_0000u, 0u), (0u, 0x1_0000u), (0x1000_1000u, 0x1_0000u), (0x1000_0000u, 0x1000u), (0xFFFF_0000u, 0x2_0000u)
                 })
        {
            var log = new Log();
            log.Allocate(start, size);
            OnlyStatic(log, $"An allocation of 0x{size:X} at 0x{start:X}");
        }

        // The last page ends exactly at the end of the address space, and the
        // emulator's own areas are never proposed.
        var last = new Log();
        last.Allocate(0xBFFF_0000, 0x2_0000);
        last.Allocate(0xFFFF_0000, 0x1_0000);
        var map = last.Map();
        Assert(map.State == GuestMapState.Current && map.Proposed[^1].Range == new GuestScanRange(0xBFFF_0000, 0x1_0000) &&
               map.Regions.Where(region => region.Reason == GuestExclusion.Reserved).Sum(region => (long)region.Range.Length) == 0x2_0000,
            "Memory from 0xC0000000 on is excluded, not proposed.");
    }

    private static void SharedMemory()
    {
        var log = new Log();
        log.Mapper("sys_mmapper_allocate_shared_memory(ipc_key=0x0, size=0x100000, flags=0x200, mem_id=*0xd0000000)");
        log.Mapper("sys_mmapper_search_and_map(start_addr=0x20000000, mem_id=0x1, flags=0x40000, alloc_addr=*0xd0000010)");
        Assert(log.Map().Proposed.Count == 1, "An attempt to map is no mapping.");
        log.Mapper("sys_mmapper_search_and_map(): Found 0x20000000 address");
        var map = log.Map();
        Assert(map.Exact && map.Proposed[^1] is { Kind: GuestRegionKind.Shared } shared && shared.Range == new GuestScanRange(0x2000_0000, 0x10_0000),
            "One size for every object is the size of a mapping.");

        // With several sizes only the smallest is certain, and the total is not.
        log.Mapper("sys_mmapper_allocate_shared_memory_from_container(ipc_key=0x0, size=0x10000, cid=0x1, flags=0x200, mem_id=*0xd0000000)");
        log.Mapper("sys_mmapper_map_shared_memory(addr=0x21000000, mem_id=0x2, flags=0x40000)");
        map = log.Map();
        Assert(!map.Exact && map.State == GuestMapState.Current && map.Proposed[^1].Range == new GuestScanRange(0x2100_0000, 0x1_0000),
            "The smallest size is the safe lower bound.");
        log.Mapper("sys_mmapper_unmap_shared_memory(addr=0x21000000, mem_id=*0xd0000000)");
        Assert(log.Map().Proposed.All(region => region.Range.Start != 0x2100_0000), "An unmapped object is withdrawn.");

        // map_shared_memory is logged before it runs: on occupied addresses it
        // failed, and a proven allocation replaces a mapping that failed.
        log.Mapper("sys_mmapper_map_shared_memory(addr=0x20000000, mem_id=0x2, flags=0x40000)");
        Assert(log.Map().State == GuestMapState.Current, "A failed mapping is no contradiction.");
        log.Mapper("sys_mmapper_map_shared_memory(addr=0x22000000, mem_id=0x2, flags=0x40000)");
        log.Allocate(0x2200_0000, 0x10_0000);
        Assert(log.Map().Proposed[^1] is { Kind: GuestRegionKind.Heap, Range.Length: 0x10_0000 }, "The proven allocation counts.");

        // Objects whose creation is not in the log.
        var unsized = new Log();
        unsized.Mapper("sys_mmapper_search_and_map(): Found 0x20000000 address");
        unsized.Allocate(0x1000_0000, Page);
        Assert(!unsized.Map().Exact && unsized.Map().Proposed.Count == 2, "A mapping without a size is left out and the total is unknown.");
        unsized.Emit("sys_mmapper TODO", "sys_mmapper_allocate_shared_memory_ext(ipc_key=0x0, size=0x20000, flags=0x200, entries=*0x0, entry_count=0x0, mem_id=*0xd0000000)");
        unsized.Emit("sys_mmapper TODO", "sys_mmapper_allocate_shared_memory_ext(): entry type = 0x1");
        unsized.Mapper("sys_mmapper_search_and_map(): Found 0x23000000 address");
        Assert(unsized.Map().Proposed[^1].Range == new GuestScanRange(0x2300_0000, 0x2_0000), "The extended call names a size too.");
    }

    private static void Graphics()
    {
        var log = new Log();
        log.Allocate(0x3000_0000, 0x80_0000);
        log.Rsx("sys_rsx_context_iomap(context_id=0x55555555, io=0x0, ea=0x30200000, size=0x200000, flags=0xe000000000000800)");
        log.Rsx("sys_rsx_context_iomap(): RSX is not idle while mapping io");
        var map = log.Map();
        Assert(map.State == GuestMapState.Current && map.Exact && map.Runs().SequenceEqual([Data, new(0x3000_0000, 0x20_0000), new(0x3040_0000, 0x40_0000)]) &&
               map.Regions.Single(region => region.Reason == GuestExclusion.Graphics).Range == new GuestScanRange(0x3020_0000, 0x20_0000),
            "Graphics memory is cut out of its allocation.");

        // The emulator can still protect a page after the game took it back.
        log.Rsx("sys_rsx_context_iounmap(context_id=0x55555555, io=0x0, size=0x200000)");
        log.Rsx("sys_rsx_context_iounmap(): RSX is not idle while unmapping io");
        Assert(log.Map().Regions.Any(region => region.Reason == GuestExclusion.Graphics), "Former graphics memory stays excluded.");
        log.Free(0x3000_0000);
        log.Allocate(0x3000_0000, 0x80_0000);
        Assert(log.Map().Regions.All(region => region.Reason != GuestExclusion.Graphics), "A new allocation starts without graphics memory.");

        // RPCS3 clears the table for freed memory with 1 MiB pages.
        log.Rsx("sys_rsx_context_iomap(context_id=0x55555555, io=0x100000, ea=0x30700000, size=0x100000, flags=0x0)");
        Assert(log.Map().Regions.Single(region => region.Reason == GuestExclusion.Graphics).Range == new GuestScanRange(0x3070_0000, Mega), "Mapped again.");
        log.Free(0x3000_0000);
        log.Allocate(0x3000_0000, 0x80_0000);
        Assert(log.Map().Regions.All(region => region.Reason != GuestExclusion.Graphics), "A free ends the mapping of 1 MiB pages.");

        // A mapping that was made before the line of its allocation was logged.
        var late = new Log();
        late.Rsx("sys_rsx_context_iomap(context_id=0x55555555, io=0x0, ea=0x30000000, size=0x100000, flags=0x0)");
        late.Allocate(0x3000_0000, 0x20_0000);
        late.Rsx("sys_rsx_context_iounmap(context_id=0x55555555, io=0x0, size=0x100000)");
        Assert(late.Map().Regions.Any(region => region.Reason == GuestExclusion.Graphics && region.Range == new GuestScanRange(0x3000_0000, Mega)), "It counts as graphics memory.");
        log.Rsx("sys_rsx_context_iomap(context_id=0x55555555, io=0x100000, ea=0x30700000, size=0x100000, flags=0x0)");
        log.Rsx("sys_rsx_context_iomap(context_id=0x55555555, io=0x100000, ea=0x30000000, size=0x100000, flags=0x0)");
        Assert(log.Map().Regions.Count(region => region.Reason == GuestExclusion.Graphics) == 2, "Replacing an entry hides the new page and keeps the old one hidden.");

        // 64 KiB pages: RPCS3 does not tell the graphics side about the free.
        foreach (var unmapped in new[] { true, false })
        {
            var small = new Log();
            small.Allocate(0x1000_0000, Page);
            small.Allocate(0x1001_0000, 0x10_0000);
            small.Rsx("sys_rsx_context_iomap(context_id=0x55555555, io=0x0, ea=0x10000000, size=0x100000, flags=0x0)");
            if (unmapped)
            {
                small.Rsx("sys_rsx_context_iounmap(context_id=0x55555555, io=0x0, size=0x100000)");
            }

            small.Free(0x1000_0000);
            small.Free(0x1001_0000);
            small.Allocate(0x1000_0000, 0x20_0000);
            Assert(small.Map().Regions.Single(region => region.Reason == GuestExclusion.Graphics).Range == new GuestScanRange(0x1000_0000, Mega),
                "A free does not end the exclusion of 64 KiB pages.");
        }

        // Calls the emulator refuses.
        foreach (var bad in new[]
                 {
                     "io=0x1000, ea=0x30100000, size=0x100000", "io=0x0, ea=0x30110000, size=0x100000", "io=0x0, ea=0x30100000, size=0x1000",
                     "io=0x0, ea=0x30100000, size=0x20100000", "io=0x0, ea=0x30100000, size=0x0"
                 })
        {
            log.Rsx($"sys_rsx_context_iomap(context_id=0x55555555, {bad}, flags=0x0)");
        }

        Assert(log.Map().Regions.Count(region => region.Reason == GuestExclusion.Graphics) == 2 && log.Map().State == GuestMapState.Current,
            "Refused graphics calls change nothing.");
    }

    // Fresh memory is kept back until it settled, by either of two clocks.
    private static void Recent()
    {
        var log = new Log { Seen = Started.AddSeconds(109) };
        log.Allocate(0x1000_0000, Page, at: 100);
        log.Allocate(0x2000_0000, Page, at: 109);
        var map = log.State.Build(Started, Started.AddSeconds(112));
        Assert(map.HasRecent && map.Proposed[^1].Range.Start == 0x1000_0000 && map.Regions[^1].Reason == GuestExclusion.Recent, "Only the fresh one waits.");
        Assert(!log.State.Build(Started, Started.AddSeconds(119)).HasRecent, "After ten seconds it is proposed.");

        // The log's clock starts late when the emulator was started long ago.
        var late = new Log { Seen = Started.AddHours(2) };
        late.Allocate(0x1000_0000, Page, at: 7200);
        Assert(late.State.Build(Started.AddHours(3), Started.AddHours(2).AddSeconds(5)).HasRecent, "Both clocks are young.");
        Assert(!late.State.Build(Started.AddHours(3), Started.AddHours(2).AddSeconds(10)).HasRecent, "It has been seen for ten seconds.");
    }

    private static void Untrusted()
    {
        // A free without its allocation: something is missing, the rest holds.
        var gap = new Log();
        gap.Allocate(0x1000_0000, Page);
        gap.Free(0x2000_0000);
        Assert(gap.Map().State == GuestMapState.Current && !gap.Map().Exact && gap.Map().Proposed.Count == 2, "A gap makes the total unknown.");

        // A memory call that is not understood may have been a free.
        foreach (var line in new[]
                 {
                     "0:01:40.000000 {PPU[0x1]} sys_memory: sys_memory_free(0x10000000)",
                     "0:01:40.000000 {PPU[0x1]} sys_memory: sys_memory_free(addr=0x1000000000)",
                     "0:01:40.000000 {PPU[0x1]} sys_memory: sys_memory_allocate(): Allocated 0x20000000 address",
                     "0:61:40.000000 {PPU[0x1]} sys_memory: sys_memory_free(addr=0x20000000)",
                     "sys_memory: sys_memory_free(addr=0x10000000)",
                     "0:01:40.000000 {PPU[0x1]} sys_mmapper: sys_mmapper_allocate_shared_memory(ipc_key=0x0, size=0x0, flags=0x0, mem_id=*0x0)",
                     "0:01:40.000000 {PPU[0x1]} sys_rsx: sys_rsx_context_iomap(context_id=0x55555555, io=0x0, size=0x100000)"
                 })
        {
            var broken = new Log();
            broken.Allocate(0x1000_0000, Page);
            broken.Line(line);
            OnlyStatic(broken, "After '" + line + "'");
            broken.Allocate(0x3000_0000, Page);
            OnlyStatic(broken, "Later lines cannot repair it; after '" + line + "'");
        }

        // Other lines are not memory calls, whatever text they carry.
        var noise = new Log();
        noise.Allocate(0x1000_0000, Page);
        noise.Line("0:01:40.000000 {PPU[0x1]} sys_tty: sys_memory_free is fun");
        noise.Line("0:01:40.000000 SYS: Title: sys_memory_free(addr=0x10000000)");
        noise.Memory("sys_memory_get_user_memory_size(mem_info=*0xd0000000)");
        Assert(noise.Map().Exact && noise.Map().Proposed.Count == 2, "Unrelated lines change nothing.");

        // Lines of several threads between a call and its result.
        var threads = new Log();
        threads.Memory("sys_memory_allocate(size=0x10000, flags=0x200, alloc_addr=*0xd0000000)");
        threads.Memory("sys_memory_allocate(size=0x100000, flags=0x400, alloc_addr=*0xd1000000)");
        threads.Allocate(0x3000_0000, 0x10_0000);
        threads.Allocate(0x1000_0000, Page);
        Assert(threads.Map().Exact && threads.Map().Proposed.Count == 3, "Interleaved threads do not mix their results.");
    }

    private sealed record Step(int Kind, int Slot, int Pages);

    // Random lives of 64 slots against a table of pages that knows nothing of
    // ranges, splitting or joining.
    private static void AgainstModel()
    {
        var steps = Gen.ListOf(Gen.Choose(0, 5).SelectMany(
            kind => Gen.Choose(0, 63).SelectMany(slot => Gen.Choose(1, 48), (slot, pages) => new Step(kind, slot, pages)),
            (_, step) => step));
        var property = Prop.ForAll(Arb.From(steps.Select(list => list.ToList())), list =>
        {
            var log = new Log();
            var live = new Dictionary<uint, uint>();
            var owner = new Dictionary<uint, long>();
            var graphics = new HashSet<uint>();
            long next = 0;
            log.Allocate(0x7000_0000, Page);
            owner[0x7000_0000] = next++;
            foreach (var step in list)
            {
                var start = (step.Slot % 2 == 0 ? 0x1000_0000u : 0x3000_0000u) + ((uint)step.Slot / 2 * Mega);
                var size = (uint)step.Pages * Page;
                switch (step.Kind)
                {
                    case 0 or 1 or 2:
                        if (Enumerable.Range(0, step.Pages).All(page => !owner.ContainsKey(start + ((uint)page * Page))))
                        {
                            log.Allocate(start, size);
                            live.Add(start, size);
                            for (var page = start; page < start + size; page += Page)
                            {
                                owner[page] = next;
                            }

                            next++;
                        }

                        break;
                    case 3:
                        if (live.Remove(start, out var length))
                        {
                            log.Free(start);
                            for (var page = start; page < start + length; page += Page)
                            {
                                owner.Remove(page);
                            }

                            // Whole pages of 1 MiB from 0x20000000 up, as RPCS3 does.
                            for (var page = start / Mega; start >= 0x2000_0000 && page < (start + length) / Mega; page++)
                            {
                                graphics.Remove(page);
                            }
                        }

                        break;
                    case 4:
                        log.Rsx($"sys_rsx_context_iomap(context_id=0x55555555, io=0x{(uint)step.Pages * Mega:x}, ea=0x{start / Mega * Mega:x}, size=0x100000, flags=0x0)");
                        graphics.Add(start / Mega);
                        break;
                    default:
                        log.Rsx($"sys_rsx_context_iounmap(context_id=0x55555555, io=0x{(uint)step.Pages * Mega:x}, size=0x100000)");
                        break;
                }
            }

            var map = log.Map();
            var proposed = Pages(map.Proposed.Where(region => region.Kind != GuestRegionKind.Static));
            var expected = owner.Where(page => !graphics.Contains(page.Key / Mega)).ToDictionary();

            // The map's own names may differ, but pages share one exactly when
            // they share an allocation.
            return map.State == GuestMapState.Current && map.Exact && proposed.Keys.ToHashSet().SetEquals(expected.Keys) &&
                   proposed.GroupBy(page => page.Value).All(group => group.Select(page => expected[page.Key]).Distinct().Count() == 1) &&
                   expected.GroupBy(page => page.Value).All(group => group.Select(page => proposed[page.Key]).Distinct().Count() == 1) &&
                   Pages(map.Regions.Where(region => region.Kind != GuestRegionKind.Static)).Keys.ToHashSet().SetEquals(owner.Keys);
        });
        Property(Seed(), "the map agrees with a table of pages", property, 300);

        static Dictionary<uint, long> Pages(IEnumerable<GuestMemoryRegion> regions) => regions
            .SelectMany(region => Enumerable.Range(0, (int)(region.Range.Length / Page)).Select(page => (region.Range.Start + ((uint)page * Page), region.Id)))
            .ToDictionary();
    }

    private static async Task LogReader(string root)
    {
        const string Head = "0:00:00.000000 RPCS3 v0.0.0-fake synthetic log\n";
        const string Boot = "0:00:01.000000 SYS: Serial: BLUS30001\n";
        static string Allocated(uint start, uint size = Page) =>
            $"\u00b7! 0:00:02.000000 {{PPU[0x1000000] Thread (main_thread) [0x0001]}} sys_memory: sys_memory_allocate(): Allocated 0x{start:x} address (size=0x{size:x})\r\n";

        var path = Path.Combine(root, "RPCS3.log");
        GuestLogMemoryMap Reader(string before) => new(path, new GuestBootIdentity(1, Started, System.Text.Encoding.UTF8.GetByteCount(before), "x"), [Data]);
        static Task<GuestMemoryMap> Read(GuestLogMemoryMap reader) => reader.ReadAsync(CancellationToken.None);

        // An earlier boot's memory is not this boot's, and the log grows.
        var old = Head + Boot + Allocated(0x5000_0000) + "0:00:03.000000 SYS: Stopping emulator...\n";
        await File.WriteAllTextAsync(path, old + Boot + Allocated(0x1000_0000));
        var reader = Reader(old);
        var map = await Read(reader);
        Assert(map.State == GuestMapState.Current && map.Proposed[^1].Range.Start == 0x1000_0000 && map.Proposed.Count == 2, "Only this boot counts.");
        await File.AppendAllTextAsync(path, Allocated(0x2000_0000));
        Assert((await Read(reader)).Proposed.Count == 3, "New lines are followed.");

        // Half a line is read when the rest arrives, and never twice.
        var line = Allocated(0x3000_0000);
        await File.AppendAllTextAsync(path, line[..60]);
        Assert((await Read(reader)).Proposed.Count == 3, "An unfinished line waits.");
        await File.AppendAllTextAsync(path, line[60..]);
        Assert((await Read(reader)).Proposed.Count == 4 && (await Read(reader)).Proposed.Count == 4, "A finished line counts once.");

        // A stop line alone ends it.
        await File.WriteAllTextAsync(Path.Combine(root, "stopped.log"), Head + Boot + Allocated(0x1000_0000) + "0:00:04.000000 SYS: Stopping emulator...\n");
        var stopped = new GuestLogMemoryMap(
            Path.Combine(root, "stopped.log"), new GuestBootIdentity(1, Started, System.Text.Encoding.UTF8.GetByteCount(Head), "x"), [Data]);
        Assert((await Read(stopped)).State == GuestMapState.Ended, "A stopped boot ends before another one starts.");

        // The boot stops; it stays over.
        await File.AppendAllTextAsync(path, "0:00:04.000000 SYS: Stopping emulator...\n" + Boot + Allocated(0x4000_0000));
        map = await Read(reader);
        Assert(map.State == GuestMapState.Ended && map.Regions.Count == 0 && (await Read(reader)).State == GuestMapState.Ended, "A stopped boot has no memory.");

        // Another boot without a stop line.
        await File.WriteAllTextAsync(path, Head + Boot + Allocated(0x1000_0000) + Boot);
        Assert((await Read(Reader(Head))).State == GuestMapState.Ended, "Another boot ends the map.");

        // Replaced, truncated and rewritten logs; a stale boot offset.
        foreach (var (name, change) in new (string, Func<string, string>)[]
                 {
                     ("truncated", text => text[..(text.Length / 2)]),
                     ("another head of the same length", text => "9" + text[1..]),
                     ("another tail of the same length", text => text.Replace("0x10000000", "0x20000000", StringComparison.Ordinal)),
                     ("emptied", _ => string.Empty)
                 })
        {
            var text = Head + Boot + Allocated(0x1000_0000);
            await File.WriteAllTextAsync(path, text);
            reader = Reader(Head);
            Assert((await Read(reader)).State == GuestMapState.Current, "The log is good before it is " + name);
            await File.WriteAllTextAsync(path, change(text));
            Assert((await Read(reader)).State == GuestMapState.Ended, "A log that was " + name + " ends the map.");
        }

        await File.WriteAllTextAsync(path, Head + Boot + Allocated(0x1000_0000));
        Assert((await Read(Reader(Head[1..]))).State == GuestMapState.Ended, "A boot that is not at its offset is not followed.");

        // A log that cannot be read proves nothing about the memory.
        reader = Reader(Head);
        _ = await Read(reader);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await LostAsync(reader, "A locked log");
        }

        Assert((await Read(reader)).State == GuestMapState.Current, "It continues when the log can be read again.");
        File.Delete(path);
        await LostAsync(reader, "A deleted log");
        await File.WriteAllTextAsync(path, Head + Boot + new string('x', 1024 * 1024));
        await LostAsync(Reader(Head), "A line longer than its limit");

        // Content over several windows with lines across their borders.
        var many = new System.Text.StringBuilder(Head + Boot);
        for (var index = 0u; index < 3000; index++)
        {
            many.Append("0:00:02.000000 noise ").Append('n', 900).Append('\n').Append(Allocated(0x1000_0000 + (index * 2 * Page)));
        }

        await File.WriteAllTextAsync(path, many.ToString());
        map = await Read(Reader(Head));
        Assert(map.Proposed.Count == 3001 && map.Exact, "No line is lost between windows: " + map.Proposed.Count);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await ThrowsAsync<OperationCanceledException>(() => Reader(Head).ReadAsync(cancelled.Token));
    }

    private static async Task LostAsync(GuestLogMemoryMap reader, string what)
    {
        var error = await ThrowsAsync<GuestSnapshotException>(() => reader.ReadAsync(CancellationToken.None));
        Assert(error.Error == GuestSnapshotError.MapLost, what + " is reported as MapLost: " + error.Error);
    }

    internal static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T ex)
        {
            return ex;
        }

        throw new InvalidOperationException("Expected " + typeof(T).Name + ".");
    }

    internal static ulong Seed() =>
        ulong.TryParse(Environment.GetEnvironmentVariable("R3_FSCHECK_SEED"), NumberStyles.None, CultureInfo.InvariantCulture, out var seed) ? seed : DefaultSeed;

    internal static void Property(ulong seed, string name, Property property, int count)
    {
        try
        {
            Check.One(name, Config.QuickThrowOnFailure.WithMaxTest(count).WithQuietOnSuccess(true)
                .WithReplay(FSharpOption<Replay>.Some(new Replay(new Rnd(seed), FSharpOption<int>.None))), property);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Property failed: {name}. Seed {seed} (R3_FSCHECK_SEED={seed}).{Environment.NewLine}{ex.Message}", ex);
        }
    }

    private static void OnlyStatic(Log log, string what)
    {
        var map = log.Map();
        Assert(map.State == GuestMapState.StaticOnly && !map.Exact && map.Regions.Single().Range == Data, what + " leaves only the static data.");
    }

    private static void Assert(bool condition, string message) => TestAssert.Assert(condition, message);

    internal sealed class Log
    {
        private long _offset = 1000;

        public GuestMemoryLog State { get; } = new([Data]);

        public DateTime Seen { get; set; } = Started;

        public void Allocate(uint start, uint size, int at = 1) =>
            Emit("sys_memory", $"sys_memory_allocate(): Allocated 0x{start:x} address (size=0x{size:x})", at);

        public void Free(uint start) => Memory($"sys_memory_free(addr=0x{start:x})");

        public void Memory(string text) => Emit("sys_memory", text);

        public void Mapper(string text) => Emit("sys_mmapper", text);

        public void Vm(string text) => Emit("sys_vm", text);

        public void Rsx(string text) => Emit("sys_rsx", text);

        public void Emit(string channel, string text, int at = 1) =>
            Line($"\u00b7W {TimeSpan.FromSeconds(at):h\\:mm\\:ss}.000000 {{PPU[0x1000000] Thread (main_thread) [0x000abc]}} {channel}: {text}");

        public void Line(string line)
        {
            _offset += line.Length;
            State.Feed(line, _offset, Seen);
        }

        public GuestMemoryMap Map() => State.Build(Started, Started.AddHours(1));
    }
}
