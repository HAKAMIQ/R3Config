using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using R3Config.Svc.Discovery;

namespace R3Config.Tests;

// Measures one whole sweep in a process of its own. It is not part of the test
// run: R3_MEASURE="<MiB> <type> <first filter>" chooses the case, and every
// count is checked against what was planted, so a fast wrong answer fails.
internal static class GuestSweepMeasureT
{
    private const uint Mega = 0x10_0000;
    private const uint Heap = 0x1000_0000;
    private const int Planted = 1000;

    public static void Run() => Task.Run(MeasureAsync).GetAwaiter().GetResult();

    private static async Task MeasureAsync()
    {
        var wanted = (Environment.GetEnvironmentVariable("R3_MEASURE") ?? "16 Unsigned32 Unknown").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var size = uint.Parse(wanted[0], CultureInfo.InvariantCulture) * Mega;
        var format = new MemoryScanFormat(Enum.Parse<MemoryValueType>(wanted[1]));
        var kind = Enum.Parse<MemoryScanKind>(wanted[2]);
        var width = format.Width;

        var guest = new GuestSweepT.Guest();
        var memory = guest.Allocate(Heap, size);
        Fill(memory);

        // The searched value: aligned, far apart, and nowhere else.
        var value = Enumerable.Range(0, width).Select(index => (byte)(0x41 + index)).ToArray();
        var places = Enumerable.Range(0, Planted).Select(index => (int)((long)index * (memory.Length - 64) / Planted / 64 * 64)).ToArray();
        foreach (var place in places)
        {
            value.CopyTo(memory.AsSpan(place));
        }

        long expected = (size + GuestSweepT.Guest.DataBytes) / width;
        if (kind == MemoryScanKind.Exact)
        {
            expected = 0;
            for (var at = 0; at + width <= memory.Length; at += width)
            {
                expected += memory.AsSpan(at, width).SequenceEqual(value) ? 1 : 0;
            }
        }

        var process = Process.GetCurrentProcess();
        Settle();
        process.Refresh();
        var heapBefore = GC.GetTotalMemory(forceFullCollection: true);
        var privateBefore = process.PrivateMemorySize64;
        var workingBefore = process.WorkingSet64;
        using var sampler = new Sampler();
        var sweep = guest.Sweep();
        var filter = new MemoryScanFilter(kind, kind == MemoryScanKind.Exact ? value : default);

        GuestSweepStep? first = null;
        var firstRun = await TimeAsync(async () => first = await sweep.FirstAsync(format, filter, width));
        Check(first!.Result.Count == expected && first.Result.Unread == 0 && first.Coverage.Percent == 100, $"First: {first.Result.Count} of {expected}.");

        // A tenth of the planted values changes.
        foreach (var place in places.Where((_, index) => index % 10 == 0))
        {
            memory[place + width - 1]++;
        }

        GuestSweepStep? next = null;
        var nextRun = await TimeAsync(async () => next = await sweep.NextAsync(first, new MemoryScanFilter(MemoryScanKind.Unchanged)));
        Check(next!.Result.Count == expected - (Planted / 10), $"Unchanged: {next.Result.Count} of {expected - (Planted / 10)}.");
        GuestSweepStep? changed = null;
        var changedRun = await TimeAsync(async () => changed = await sweep.NextAsync(first, new MemoryScanFilter(MemoryScanKind.Changed)));
        Check(changed!.Result.Count == Planted / 10, $"Changed: {changed.Result.Count} of {Planted / 10}.");
        var firstBytes = first.Result.Bytes;
        var nextBytes = next.Result.Bytes;
        var peakPrivate = sampler.PrivatePeak - privateBefore;
        var peakWorking = sampler.WorkingPeak - workingBefore;

        // Cancelled in the middle of a scan, at several moments. Nothing is
        // held then: two unknown results of the largest sizes do not fit.
        first = null;
        next = null;
        changed = null;
        var cancelled = new List<double>();
        var total = firstRun.Ms;
        foreach (var share in new[] { 0.1, 0.35, 0.6, 0.85 })
        {
            using var source = new CancellationTokenSource();
            var run = sweep.FirstAsync(format, filter, width, null, 0, source.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(total * share));
            var clock = Stopwatch.StartNew();
            await source.CancelAsync();
            try
            {
                await run;
            }
            catch (OperationCanceledException)
            {
                cancelled.Add(clock.Elapsed.TotalMilliseconds);
            }
        }

        Settle();
        await Task.Delay(200);
        process.Refresh();
        Console.WriteLine("MEASURE " + JsonSerializer.Serialize(new
        {
            mib = size / Mega,
            type = format.Type.ToString(),
            kind = kind.ToString(),
            candidates = expected,
            firstMs = Math.Round(firstRun.Ms),
            unchangedMs = Math.Round(nextRun.Ms),
            changedMs = Math.Round(changedRun.Ms),
            firstAllocatedMiB = Mib(firstRun.Allocated),
            unchangedAllocatedMiB = Mib(nextRun.Allocated),
            gc = new[] { firstRun.Collections, nextRun.Collections, changedRun.Collections },
            gcPauseMs = Math.Round(firstRun.PauseMs + nextRun.PauseMs + changedRun.PauseMs),
            keptMiB = Mib(firstBytes),
            keptNextMiB = Mib(nextBytes),
            peakPrivateAboveStartMiB = Mib(peakPrivate),
            peakWorkingSetAboveStartMiB = Mib(peakWorking),
            startWorkingSetMiB = Mib(workingBefore),
            cancelMs = cancelled.Select(value => Math.Round(value, 1)).ToArray(),
            managedLeftMiB = Mib(GC.GetTotalMemory(forceFullCollection: true) - heapBefore),
            privateLeftMiB = Mib(process.PrivateMemorySize64 - privateBefore)
        }));
        GC.KeepAlive(guest);
    }

    // Like a game: zero pages, noise, and pages of small numbers.
    private static void Fill(byte[] memory)
    {
        var random = new Random(1);
        for (var page = 0; page < memory.Length; page += 4096)
        {
            var bytes = memory.AsSpan(page, 4096);
            var sort = random.Next(3);
            if (sort == 1)
            {
                random.NextBytes(bytes);
            }

            for (var at = 3; sort == 2 && at < bytes.Length; at += 4)
            {
                bytes[at] = (byte)random.Next(1, 200);
            }
        }
    }

    private sealed record Timed(double Ms, long Allocated, int Collections, double PauseMs);

    private static async Task<Timed> TimeAsync(Func<Task> work)
    {
        var allocated = GC.GetTotalAllocatedBytes();
        var pause = GC.GetTotalPauseDuration();
        var collections = GC.CollectionCount(0);
        var clock = Stopwatch.StartNew();
        await work();
        return new Timed(
            clock.Elapsed.TotalMilliseconds,
            GC.GetTotalAllocatedBytes() - allocated,
            GC.CollectionCount(0) - collections,
            (GC.GetTotalPauseDuration() - pause).TotalMilliseconds);
    }

    private static double Mib(long bytes) => Math.Round(bytes / 1048576d, 1);

    private static void Settle()
    {
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    private static void Check(bool condition, string message) => TestAssert.Assert(condition, message);

    // The highest use seen every few milliseconds, whatever the collector does
    // in between.
    private sealed class Sampler : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Thread _thread;
        private long _private;
        private long _working;

        public Sampler()
        {
            _thread = new Thread(() =>
            {
                using var process = Process.GetCurrentProcess();
                while (!_stop.IsCancellationRequested)
                {
                    process.Refresh();
                    Volatile.Write(ref _private, Math.Max(_private, process.PrivateMemorySize64));
                    Volatile.Write(ref _working, Math.Max(_working, process.WorkingSet64));
                    Thread.Sleep(5);
                }
            })
            { IsBackground = true, Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        public long PrivatePeak => Volatile.Read(ref _private);

        public long WorkingPeak => Volatile.Read(ref _working);

        public void Dispose()
        {
            _stop.Cancel();
            _thread.Join();
            _stop.Dispose();
        }
    }
}
