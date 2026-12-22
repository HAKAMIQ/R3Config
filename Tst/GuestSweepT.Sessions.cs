using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using R3Config.Svc.Discovery;

namespace R3Config.Tests;

// Whole sweeps over a guest that can free, replace, protect and restart while
// it is read. Its memory calls reach the sweep only as log lines.
internal static partial class GuestSweepT
{
    private const uint Mega = 0x10_0000;
    private const uint HeapA = 0x1000_0000;
    private const uint HeapB = 0x3000_0000;
    private static readonly MemoryScanFormat Number32 = new(MemoryValueType.Unsigned32);
    private static readonly MemoryScanFilter Unknown = new(MemoryScanKind.Unknown);
    private static readonly GuestSweepBudget Plenty = new() { FreeNow = () => long.MaxValue };

    private static async Task Sessions()
    {
        await Borders();
        await Refinement();
        await Freed();
        await Distrusted();
        await Restarted();
        await Cancelled();
        await Budget();
        await Excluded();
        await Unreadable();
        await Settling();
        await Pointers();
        await Lineage();
    }

    private static async Task Borders()
    {
        // 40 MiB in two allocations that touch, beside the static data.
        var guest = new Guest();
        guest.Allocate(HeapA, 24 * Mega);
        guest.Allocate(HeapA + (24 * Mega), 16 * Mega);
        const uint Limit = GuestSnapshotRules.MaxBytes;
        var border = HeapA + Limit - Guest.DataBytes;
        uint[] places =
        [
            Guest.Data, Guest.Data + Guest.DataBytes - 4, HeapA, HeapA + 1001, border - 8, border - 2, border + 4,
            HeapA + (24 * Mega) - 2, border + Limit - 7, border + Limit - 1, HeapA + (40 * Mega) - 4
        ];
        foreach (var place in places)
        {
            guest.Put(place, 0x1234_5678);
        }

        var seen = new List<GuestSweepProgress>();
        var step = await guest.Sweep().FirstAsync(Number32, Exact(0x1234_5678), 1, new Sink(seen.Add));
        Assert(Addresses(step).SequenceEqual(places.Order()),
            "Values across parts and allocations are found once: " + string.Join(" ", Addresses(step).Select(item => item.ToString("X8", CultureInfo.InvariantCulture))));
        Assert(step.Result.Examined == (40 * Mega) - 3 + Guest.DataBytes - 3 && step.Result.Unread == 0, "Every address is looked at once: " + step.Result.Examined);
        Assert(step.Batches == 3 && guest.Requests.Count == 3 && guest.Requests.All(ranges => ranges.Sum(range => (long)range.Length) <= Limit),
            "Three snapshots of at most 16 MiB.");
        Assert(guest.Buffers.Count == 1, "The next batch is read into the memory of the last one.");
        Assert(seen.Count == 3 && seen.Zip(seen.Skip(1)).All(pair => pair.First.Read < pair.Second.Read) && seen[^1].Read == seen[^1].Total &&
               seen.All(item => item.Total == seen[0].Total && item.Phase == GuestSweepPhase.Reading), "Progress is measured and ends at its total.");
        Assert(step.Coverage.Percent == 100 && step.Coverage.ScannedBytes == (40 * Mega) + Guest.DataBytes && step.Coverage.ExcludedBytes == 0 && !step.Paused,
            "All known memory was covered.");
        guest.Paused = true;
        Assert((await guest.Sweep().FirstAsync(Number32, Exact(1), 4)).Paused, "Paused only when every part was.");

        // Two allocations that only follow each other in the list.
        guest = new Guest();
        guest.Allocate(HeapA, Mega);
        guest.Allocate(HeapB, Mega);
        guest.Put(HeapA + Mega - 4, 0x0000_1234);
        guest.Put(HeapB, 0x5678_0000);
        Assert((await guest.Sweep().FirstAsync(Number32, Exact(0x1234_5678), 2)).Result.Count == 0, "No value spans a gap.");
    }

    private static async Task Refinement()
    {
        var guest = new Guest();
        guest.Allocate(HeapA, 40 * Mega);
        var random = new Random(7);
        for (var at = HeapA; at < HeapA + (40 * Mega); at += 64 * 1024)
        {
            guest.Put(at + 4 + ((uint)random.Next(0x3000) * 4), 30);
        }

        guest.Put(HeapA + (33 * Mega), 30);
        var sweep = guest.Sweep();
        var first = await sweep.FirstAsync(Number32, Exact(30), 4);
        var found = Addresses(first);
        Assert(found.Length == 641, "The decoys and the value: " + found.Length);
        guest.Put(HeapA + (33 * Mega), 29);
        var before = guest.RequestedBytes;
        var next = await sweep.NextAsync(first, new MemoryScanFilter(MemoryScanKind.Decreased));
        Assert(Addresses(next).SequenceEqual([HeapA + (33 * Mega)]) && next.Result.ValueAt(0).SequenceEqual(new byte[] { 0, 0, 0, 29 }), "The value that fell.");
        Assert(guest.RequestedBytes - before <= 40 * Mega && next.Session == first.Session && next.Sequence > first.Sequence, "One session, read again.");
        before = guest.RequestedBytes;
        next = await sweep.NextAsync(next, new MemoryScanFilter(MemoryScanKind.Unchanged));
        Assert(guest.RequestedBytes - before == 4 && next.Result.Count == 1 && next.Coverage.Percent == 100,
            "One candidate costs four bytes: " + (guest.RequestedBytes - before));
        Assert(Addresses(first).SequenceEqual(found) && (await sweep.NextAsync(first, Exact(30))).Result.Count == 640, "The earlier result is still whole.");

        // Nothing left: the next scan still proves that the boot is the same.
        var none = await sweep.NextAsync(next, Exact(77));
        Assert(none.Result.Count == 0 && (await sweep.NextAsync(none, Exact(77))).Result.Count == 0, "No candidates stay no candidates.");
        guest.Reboot();
        await FailsAsync(GuestSnapshotError.SessionChanged, () => sweep.NextAsync(none, Exact(77)), "An empty result of another boot");
    }

    // Memory that goes while it is read, or between two scans.
    private static async Task Freed()
    {
        foreach (var again in new[] { false, true })
        {
            foreach (var late in new[] { false, true })
            {
                var guest = new Guest();
                guest.Allocate(HeapA, 10 * Mega);
                guest.Allocate(HeapB, 20 * Mega);
                guest.Put(HeapA + 0x500, 5);
                guest.Put(HeapB + 0x500, 5);
                guest.Put(HeapB + (19 * Mega), 5);

                // HeapA is in the first snapshot.
                guest.Before = read =>
                {
                    if (read == (late ? 2 : 1))
                    {
                        guest.Free(HeapA);
                        if (again)
                        {
                            guest.Allocate(HeapA, 10 * Mega);
                            guest.Put(HeapA + 0x500, 5);
                        }
                    }
                };
                var name = $"Freed {(late ? "after" : "while")} it was read, {(again ? "allocated again" : "gone")}";
                var step = await guest.Sweep().FirstAsync(Number32, Exact(5), 4);
                Assert(Addresses(step).SequenceEqual([HeapB + 0x500, HeapB + (19 * Mega)]), name + ": nothing of it is kept, " + step.Result.Count);
                Assert(step.Coverage.Excluded(GuestExclusion.Changed) == 10 * Mega && step.Coverage.Percent is < 100 and > 60, name + ": it is not called covered.");
                Assert(!late || step.Result.Unread >= 1, name + ": the dropped candidate is counted.");
            }
        }

        // Between two scans. Reused addresses hold another object.
        var other = new Guest();
        other.Allocate(HeapA, 2 * Mega);
        other.Allocate(HeapB, 2 * Mega);
        other.Put(HeapA + 0x500, 5);
        other.Put(HeapB + 0x500, 5);
        var sweep = other.Sweep();
        var first = await sweep.FirstAsync(Number32, Exact(5), 4);
        other.Free(HeapA);
        other.Allocate(HeapA, 2 * Mega);
        other.Put(HeapA + 0x500, 5);
        var next = await sweep.NextAsync(first, Exact(5));
        Assert(Addresses(next).SequenceEqual([HeapB + 0x500]) && next.Result.Unread == 1 && next.Coverage.Excluded(GuestExclusion.Changed) == 2 * Mega,
            "A reused address does not go on as the old one.");

        // New memory is not in a refinement, only in the next first scan.
        other.Allocate(HeapB + (8 * Mega), Mega);
        other.Put(HeapB + (8 * Mega), 5);
        Assert((await sweep.NextAsync(next, Exact(5))).Result.Count == 1 && (await sweep.FirstAsync(Number32, Exact(5), 4)).Result.Count == 3,
            "New memory needs a new scan.");
    }

    private static async Task Distrusted()
    {
        // The log contradicts itself in the middle: only static data is left.
        var guest = new Guest();
        guest.Allocate(HeapA, 20 * Mega);
        guest.Put(HeapA, 5);
        guest.Put(Guest.Data, 5);
        guest.Before = read =>
        {
            if (read == 2)
            {
                guest.Log.Memory("sys_memory_free(?)");
            }
        };
        var step = await guest.Sweep().FirstAsync(Number32, Exact(5), 4);
        Assert(Addresses(step).SequenceEqual([Guest.Data]) && step.Coverage.Map == GuestMapState.StaticOnly && step.Coverage.Percent is null,
            "A contradiction withdraws all dynamic memory.");

        // The log cannot be read any more.
        var lost = new Guest();
        lost.Allocate(HeapA, 20 * Mega);
        lost.Before = read => lost.MapFault = read == 2 ? new GuestSnapshotException(GuestSnapshotError.MapLost, "x") : null;
        await FailsAsync(GuestSnapshotError.MapLost, () => lost.Sweep().FirstAsync(Number32, Exact(5), 4), "A lost log");
    }

    private static async Task Restarted()
    {
        foreach (var batch in new[] { 1, 2, 3 })
        {
            var guest = new Guest();
            guest.Allocate(HeapA, 40 * Mega);
            var sweep = guest.Sweep();
            var earlier = await sweep.FirstAsync(Number32, Exact(0), 64);
            guest.Reads = 0;
            guest.Before = read =>
            {
                if (read == batch)
                {
                    guest.Reboot();
                }
            };
            var error = await GuestMemoryMapT.ThrowsAsync<GuestSnapshotException>(() => sweep.FirstAsync(Number32, Exact(0), 64));
            Assert(error.Error is GuestSnapshotError.BootChanged or GuestSnapshotError.SessionChanged, $"A restart in batch {batch} ends the sweep: {error.Error}");
            Assert(!sweep.Session.IsCurrent(earlier.Mark), $"A restart in batch {batch} ends what came before.");
            await FailsAsync(GuestSnapshotError.SessionChanged, () => sweep.NextAsync(earlier, Exact(0)), "A result of the old boot");
        }

        // Restarted after the last batch, seen only in the log.
        var late = new Guest();
        late.Allocate(HeapA, Mega);
        var last = late.Sweep();
        late.After = _ => late.Ended = true;
        await FailsAsync(GuestSnapshotError.SessionChanged, () => last.FirstAsync(Number32, Exact(0), 64), "A log that ended");
    }

    private static async Task Cancelled()
    {
        var guest = new Guest();
        guest.Allocate(HeapA, 40 * Mega);
        guest.Put(HeapA + 64, 9);
        var sweep = guest.Sweep(Plenty);
        var kept = await sweep.FirstAsync(Number32, Exact(9), 4);
        foreach (var stage in new[] { "before", "reading", "after a batch", "refining" })
        {
            using var source = new CancellationTokenSource();
            guest.Reads = 0;
            guest.Before = read =>
            {
                if (stage == "reading" && read == 2)
                {
                    source.Cancel();
                }
            };
            if (stage is "before" or "refining")
            {
                await source.CancelAsync();
            }

            var progress = new Sink(_ =>
            {
                if (stage == "after a batch")
                {
                    source.Cancel();
                }
            });
            await GuestMemoryMapT.ThrowsAsync<OperationCanceledException>(() => stage == "refining"
                ? sweep.NextAsync(kept, Exact(9), progress, source.Token)
                : sweep.FirstAsync(Number32, Unknown, 4, progress, 0, source.Token));
            Assert(guest.Reads <= (stage == "reading" ? 2 : stage == "after a batch" ? 1 : 0), $"Cancelled {stage}: nothing more is read ({guest.Reads}).");
            guest.Before = null;
            Assert((await sweep.NextAsync(kept, Exact(9))).Result.Count == 1, $"Cancelled {stage}: the earlier result goes on.");
        }
    }

    private static async Task Budget()
    {
        var guest = new Guest();
        guest.Allocate(HeapA, 40 * Mega);
        guest.Put(HeapA + 64, 9);

        async Task Refused(GuestSweepBudget budget, MemoryScanFilter filter, MemoryScanLimit limit, int reads, long held, string what)
        {
            guest.Reads = 0;
            var sweep = guest.Sweep(budget);
            var error = await GuestMemoryMapT.ThrowsAsync<MemoryScanLimitException>(() => sweep.FirstAsync(Number32, filter, 4, null, held));
            Assert(error.Limit == limit && guest.Reads <= reads, $"{what}: {error.Limit} after {guest.Reads} reads.");
            Assert((await sweep.FirstAsync(Number32, Exact(9), 4, null, held)).Result.Count == 1, what + ": a known value can still be searched.");
        }

        await Refused(Plenty with { Kept = 30 * Mega }, Unknown, MemoryScanLimit.KeptBytes, 0, 0, "An unknown value over the budget");
        await Refused(Plenty with { Together = 60 * Mega }, Unknown, MemoryScanLimit.KeptBytes, 0, 30 * Mega, "Two results over the budget");
        await Refused(Plenty with { FreeNow = () => 512 * Mega }, Unknown, MemoryScanLimit.FreeMemory, 0, 0, "A computer without free memory");

        // A range that accepts everything is stopped as it grows.
        var all = new MemoryScanFilter(MemoryScanKind.Between, new byte[4], new byte[] { 255, 255, 255, 255 });
        await Refused(Plenty with { Kept = 18 * Mega }, all, MemoryScanLimit.KeptBytes, 2, 0, "A wide range over the budget");
        await Refused(Plenty with { FreeNow = () => 512 * Mega }, all, MemoryScanLimit.FreeMemory, 3, 0, "A wide range without free memory");

        // Unknown free memory does not block, and a small result never asks.
        var whole = await guest.Sweep(Plenty with { FreeNow = () => null }).FirstAsync(Number32, Unknown, 4);
        Assert(whole.Result.Count == ((40 * Mega) + Guest.DataBytes) / 4, "Unknown free memory.");
        var small = new Guest();
        small.Allocate(HeapA, Mega);
        Assert((await small.Sweep(Plenty with { FreeNow = () => 0 }).FirstAsync(Number32, Unknown, 4)).Result.Count > 0, "A small result needs no reserve.");
    }

    // Whatever the map excludes is never asked for.
    private static async Task Excluded()
    {
        var guest = new Guest();
        guest.Allocate(HeapA, 20 * Mega);
        guest.Allocate(0xBFF0_0000, 2 * Mega);
        guest.Log.Rsx("sys_rsx_context_iomap(context_id=0x55555555, io=0x0, ea=0x10500000, size=0x300000, flags=0x0)");
        guest.Put(HeapA + (6 * Mega), 5);
        guest.Put(0xC000_0000, 5);
        guest.Put(HeapA, 5);
        var sweep = guest.Sweep();
        var step = await sweep.FirstAsync(Number32, Exact(5), 4);

        // Pages that become graphics memory after they were found.
        guest.Log.Rsx("sys_rsx_context_iomap(context_id=0x55555555, io=0x300000, ea=0x10000000, size=0x100000, flags=0x0)");
        var next = await sweep.NextAsync(step, Exact(5));
        Assert(Addresses(step).SequenceEqual([HeapA]) && next.Result.Count == 0 && next.Result.Unread == 1, "Excluded values are neither found nor kept.");
        Assert(step.Coverage.Excluded(GuestExclusion.Graphics) == 3 * Mega && step.Coverage.Excluded(GuestExclusion.Reserved) == Mega &&
               step.Coverage.Percent is < 100, "Coverage names what was left out.");
        Assert(guest.Requests.SelectMany(ranges => ranges).All(
                range => range.End <= 0xC000_0000 && (range.End <= HeapA + (5 * Mega) || range.Start >= HeapA + (8 * Mega))),
            "Graphics and emulator memory is never read.");
        Assert(guest.Requests.Skip(step.Batches).SelectMany(ranges => ranges).All(range => range.Start >= HeapA + Mega || range.End <= HeapA),
            "Nor is memory that became graphics memory.");

        // Memory that becomes graphics memory while the first part is read.
        guest = new Guest();
        guest.Allocate(HeapA, 40 * Mega);
        guest.Put(HeapA + (30 * Mega), 5);
        guest.Before = read =>
        {
            if (read == 1)
            {
                guest.Log.Rsx("sys_rsx_context_iomap(context_id=0x55555555, io=0x0, ea=0x11e00000, size=0x100000, flags=0x0)");
            }
        };
        step = await guest.Sweep().FirstAsync(Number32, Exact(5), 4);
        Assert(step.Result.Count == 0 && step.Coverage.Excluded(GuestExclusion.Changed) == Mega &&
               guest.Requests.SelectMany(ranges => ranges).All(range => range.End <= HeapA + (30 * Mega) || range.Start >= HeapA + (31 * Mega)),
            "The map is read again before every part.");
    }

    private static async Task Unreadable()
    {
        var guest = new Guest();
        guest.Allocate(HeapA, 20 * Mega);
        guest.Put(HeapA + (4 * Mega), 5);
        guest.Protect(HeapA + (4 * Mega), Page);
        guest.Protect(HeapA + (17 * Mega), Page);
        var step = await guest.Sweep().FirstAsync(Number32, Exact(5), 4);
        Assert(step.Result.Count == 0 && step.Result.Unread == 2 * Page / 4 && step.Coverage.Excluded(GuestExclusion.Unreadable) == 2 * Page &&
               step.Coverage.Percent == 99, "Unreadable pages are counted, not taken for zeros: " + step.Result.Unread);

        // Many holes: more pieces than one scan may have.
        guest = new Guest();
        guest.Allocate(HeapA, 2 * Mega);
        for (var page = HeapA; page < HeapA + (2 * Mega); page += 2 * Page)
        {
            guest.Protect(page, Page);
            guest.Put(page + Page, 5);
        }

        var sweep = guest.Sweep();
        step = await sweep.FirstAsync(Number32, Exact(5), 4);
        Assert(step.Result.Count == 256 && step.Coverage.Excluded(GuestExclusion.Unreadable) == Mega,
            "Every readable page between holes is searched: " + step.Result.Count);

        // A candidate whose page is protected later is lost, not zero.
        guest.Protect(HeapA + Page, Page);
        var next = await sweep.NextAsync(step, Exact(5));
        Assert(next.Result.Count == 255 && next.Result.Unread == 1, "A protected page leaves the result: " + next.Result.Count);

        // Nothing at all could be read.
        guest = new Guest();
        guest.Protect(Guest.Data, Guest.DataBytes);
        step = await guest.Sweep().FirstAsync(Number32, Exact(5), 4);
        Assert(step.Result.Count == 0 && step.Coverage.ScannedBytes == 0 && step.Coverage.Percent is null, "Without dynamic memory there is no share to name.");
    }

    private static async Task Settling()
    {
        // Fresh memory is waited for, then searched.
        var guest = new Guest { Now = After(100) };
        guest.Log.Seen = After(95);
        guest.Allocate(HeapA, Mega, at: 95);
        guest.Put(HeapA, 5);
        var clock = new FastClock { Step = span => guest.Now += span };
        var phases = new List<GuestSweepPhase>();
        var step = await guest.Sweep(clock: clock).FirstAsync(Number32, Exact(5), 4, new Sink(item => phases.Add(item.Phase)));
        Assert(step.Result.Count == 1 && phases[0] == GuestSweepPhase.Settling && phases[^1] == GuestSweepPhase.Reading && clock.Elapsed < GuestSweep.MaxSettle,
            "Fresh memory is searched after it settled.");

        // A game that never stops allocating is searched without the fresh part.
        var busy = new Guest { Now = After(100) };
        busy.Allocate(HeapA, Mega);
        busy.Put(HeapA, 5);
        busy.Log.Seen = busy.Now;
        busy.Allocate(HeapB, Mega, at: 100);
        clock = new FastClock
        {
            Step = span =>
            {
                busy.Now += span;
                busy.Log.Seen = busy.Now;
                busy.Free(HeapB);
                busy.Allocate(HeapB, Mega, at: (int)(busy.Now - After(0)).TotalSeconds);
            }
        };
        step = await busy.Sweep(clock: clock).FirstAsync(Number32, Exact(5), 4);
        Assert(step.Result.Count == 1 && step.Coverage.Excluded(GuestExclusion.Recent) == Mega && clock.Elapsed >= GuestSweep.MaxSettle, "Waiting has an end.");
    }

    private static async Task Pointers()
    {
        // Static data -> object in the first batch -> value in the last one.
        var guest = new Guest();
        guest.Allocate(HeapA, 40 * Mega);
        guest.Allocate(HeapB, Mega);
        guest.Put(Guest.Data + 0x40, HeapA + 0x1000);
        guest.Put(HeapA + 0x1000 + 0x20, HeapB + 0x800);
        var sweep = guest.Sweep();
        var module = new GuestScanRange(Guest.Data, Guest.DataBytes);
        var chains = (await sweep.FindPointersAsync(module, HeapB + 0x810, [new PointerWindow(0, 0x20)], 3, [])).Chains;
        Assert(chains.Any(chain => chain.RootOffset == 0x40 && chain.Offsets.SequenceEqual([0x20, 0x10])), "A chain over several batches is found: " + chains.Count);
        Assert((await sweep.FindPointersAsync(module, 0x5000_0000, [default], 1, [])).Chains.Count == 0, "Nothing points into memory that is not there.");
    }

    private static async Task Lineage()
    {
        var guest = new Guest();
        guest.Allocate(HeapA, Mega);
        guest.Put(HeapA, 5);
        var sweep = guest.Sweep();
        var first = await sweep.FirstAsync(Number32, Exact(5), 4);
        var other = await sweep.FirstAsync(Number32, Exact(5), 4);
        var unchanged = new MemoryScanFilter(MemoryScanKind.Unchanged);
        var next = await sweep.NextAsync(first, unchanged);
        var refined = ValueDiscovery.Begin(first.Session, first.Result, first.Sequence)
            .Refine(next.Session, next.Sequence, next.Result, unchanged, DiscoveryObservation.UnchangedControl);
        Assert(refined.Result.Count == 1, "A refinement continues its own trace.");
        Throws<ArgumentException>(() => ValueDiscovery.Begin(other.Session, other.Result, other.Sequence)
            .Refine(next.Session, next.Sequence, next.Result, unchanged, DiscoveryObservation.UnchangedControl));
    }

    private static DateTime After(int seconds) => GuestMemoryMapT.Started.AddSeconds(seconds);

    private static MemoryScanFilter Exact(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return new MemoryScanFilter(MemoryScanKind.Exact, bytes);
    }

    private static uint[] Addresses(GuestSweepStep step) => [.. Enumerable.Range(0, step.Result.Count).Select(step.Result.AddressAt)];

    private static async Task FailsAsync(GuestSnapshotError expected, Func<Task> action, string what)
    {
        var error = await GuestMemoryMapT.ThrowsAsync<GuestSnapshotException>(action);
        Assert(error.Error == expected, $"{what}: expected {expected}, was {error.Error}: {error.Message}");
    }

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

        throw new InvalidOperationException("Expected " + typeof(T).Name + ".");
    }

    internal sealed class Sink(Action<GuestSweepProgress> report) : IProgress<GuestSweepProgress>
    {
        public void Report(GuestSweepProgress value) => report(value);
    }

    // Every wait is over at once and moves the clock on by its length.
    private sealed class FastClock : TimeProvider
    {
        private long _now;

        public Action<TimeSpan>? Step { get; init; }

        public TimeSpan Elapsed => TimeSpan.FromTicks(_now);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _now += dueTime.Ticks;
            Step?.Invoke(dueTime);
            return TimeProvider.System.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    // A game in this process: its memory, its log and its boot. It is also the
    // reader, so that sizes a real connection needs many seconds for are quick.
    internal sealed class Guest : IGuestSnapshotReader, IGuestBootProbe, IGuestMemoryMapSource
    {
        public const uint Data = 0x0100_0000;
        public const uint DataBytes = 0x3_0000;
        private static readonly GuestGameKey Key = new("TEST00000", "01.00", new string('a', 40));
        private readonly SortedDictionary<uint, byte[]> _memory = new() { [Data] = new byte[DataBytes] };
        private readonly HashSet<uint> _protected = [];
        private readonly GuestBatchMemory _batch = new();
        private long _boot;

        public GuestMemoryMapT.Log Log { get; } = new();

        public List<IReadOnlyList<GuestScanRange>> Requests { get; } = [];

        // The arrays the batches were read into.
        public HashSet<byte[]> Buffers { get; } = [];

        public long RequestedBytes => Requests.Sum(ranges => ranges.Sum(range => (long)range.Length));

        public int Reads { get; set; }

        public bool Paused { get; set; }

        public bool Ended { get; set; }

        public DateTime Now { get; set; } = GuestMemoryMapT.Started.AddHours(1);

        public Exception? MapFault { get; set; }

        // Called with the number of the read, before and after its bytes are taken.
        public Action<int>? Before { get; set; }

        public Action<int>? After { get; set; }

        public GuestSweep Sweep(GuestSweepBudget? budget = null, TimeProvider? clock = null) => new(
            new GuestSnapshotSession(this, this, new GuestSnapshotRequest(Key, [new GuestScanRange(Data, DataBytes)]), CheatProvenance.SyntheticFixture),
            this, budget, clock);

        public byte[] Allocate(uint start, uint size, int at = 1)
        {
            Log.Allocate(start, size, at);
            return _memory[start] = new byte[size];
        }

        public void Free(uint start)
        {
            _memory.Remove(start);
            Log.Free(start);
        }

        public void Reboot() => _boot++;

        public void Put(uint address, uint value)
        {
            for (var index = 0; index < 4; index++)
            {
                var at = address + (uint)index;
                var (start, memory) = _memory.Last(item => item.Key <= at);
                memory[at - start] = (byte)((value >> (24 - (index * 8))) & 0xFF);
            }
        }

        public void Protect(uint start, uint length)
        {
            for (var page = start; page < start + length; page += Page)
            {
                _protected.Add(page);
            }
        }

        public Task<GuestMemoryMap> ReadAsync(CancellationToken cancellationToken) =>
            MapFault is not null ? Task.FromException<GuestMemoryMap>(MapFault)
            : Task.FromResult(Ended ? new GuestMemoryMap(GuestMapState.Ended, [], exact: false) : Log.State.Build(GuestMemoryMapT.Started, Now));

        public Task<GuestBootObservation?> ObserveAsync(CancellationToken cancellationToken) =>
            Task.FromResult<GuestBootObservation?>(new(Key, new GuestBootIdentity(1, GuestMemoryMapT.Started, _boot, "x")));

        public Task<GuestSnapshotData> ReadAsync(GuestSnapshotRequest request, bool synthetic, CancellationToken cancellationToken)
        {
            Reads++;
            Before?.Invoke(Reads);
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request.Ranges);
            var readable = new List<GuestSnapshotRegion>();
            var unreadable = new List<GuestScanRange>();
            var lease = _batch.Rent((int)request.Ranges.Sum(range => (long)range.Length));
            var left = lease.Memory;
            Buffers.Add(MemoryMarshal.TryGetArray<byte>(left, out var buffer) ? buffer.Array! : []);
            foreach (var range in request.Ranges)
            {
                var start = range.Start;
                var good = May(start);
                for (var next = (((ulong)range.Start / Page) + 1) * Page; next < range.End; next += Page)
                {
                    if (May((uint)next) != good)
                    {
                        Emit(start, (uint)(next - start), good);
                        (start, good) = ((uint)next, !good);
                    }
                }

                Emit(start, (uint)(range.End - start), good);
            }

            After?.Invoke(Reads);
            return Task.FromResult(
                new GuestSnapshotData(Key, "Synthetic Title", "RPCS3 v0.0.0-fake", Paused, readable, unreadable, null, 1, 2) { Memory = lease });

            bool May(uint address) => !_protected.Contains(address & ~(Page - 1)) &&
                                      _memory.Any(item => item.Key <= address && address < item.Key + (ulong)item.Value.Length);

            void Emit(uint start, uint length, bool good)
            {
                if (!good)
                {
                    unreadable.Add(new GuestScanRange(start, length));
                    return;
                }

                var bytes = left[..(int)length];
                left = left[(int)length..];
                bytes.Span.Clear();
                foreach (var (at, memory) in _memory)
                {
                    var from = Math.Max((ulong)at, start);
                    var to = Math.Min(at + (ulong)memory.Length, start + (ulong)length);
                    if (from < to)
                    {
                        memory.AsSpan((int)(from - at), (int)(to - from)).CopyTo(bytes.Span[(int)(from - start)..]);
                    }
                }

                readable.Add(new GuestSnapshotRegion(start, bytes));
            }
        }
    }
}
