using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using R3Config.Svc;
using R3Config.Svc.Discovery;
using static R3Config.Tests.TestAssert;

namespace R3Config.Tests;

// The same work many times over in one process: what is closed must be
// collected, and memory and handles must not grow with every round.
internal static class ResourceStabilityT
{
    private const int Rounds = 20;
    private const long Allowed = 4L * 1024 * 1024;
    private const int AllowedHandles = 24;

    public static void Run(string tempRoot)
    {
        MainWindowModels(Path.Combine(tempRoot, "resource-stability"));
        Repeat("log analysis", ReadLog);
        Repeat("memory search and pointers", () => Task.Run(SearchAsync).GetAwaiter().GetResult());
        Console.WriteLine("Resource stability PASS.");
    }

    private static void MainWindowModels(string dir)
    {
        var install = MainCommandsT.Install(dir);
        OpenAndClose(install);
        var handles = Handles();
        var closed = Enumerable.Range(0, Rounds).Select(_ => OpenAndClose(install)).ToArray();
        Settle();
        var alive = closed.Count(item => item.IsAlive);

        // The last one can still be reachable from a finished background task.
        Assert(alive <= 1, $"{alive} of {Rounds} closed view models are still in memory.");
        var grown = Handles() - handles;
        Assert(grown <= AllowedHandles, $"{grown} more handles after {Rounds} view models.");
        Console.WriteLine($"  main view models: {alive} of {Rounds} alive, handles {grown:+0;-0;0}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OpenAndClose(Mdl.Rpcs3InstallDescriptor install)
    {
        using var main = MainCommandsT.Open(install, new MainCommandsT.State());
        main.LoadR3Ui();
        return new WeakReference(main);
    }

    private static void ReadLog()
    {
        var lines = Enumerable.Range(0, 20_000).Select(at => at switch
        {
            0 => "RPCS3 v0.0.40-20772-5a561078 Alpha",
            1 => "\u00b7! 0:00:00.413608 SYS: Serial: BLES00029",
            _ => $"\u00b7E 0:00:{at % 60:00}.000000 {{PPU[0x{at:x7}]}} sys_fs: event {at}"
        });
        var session = Rpcs3LogParser.Parse(lines, null, "BLES00029");
        Assert(session.GameSerial == "BLES00029", "The log of the round was not read.");
    }

    private static async Task SearchAsync()
    {
        const uint heap = 0x1000_0000;
        var guest = new GuestSweepT.Guest();
        var memory = guest.Allocate(heap, 0x40_0000);
        for (var at = 0; at < memory.Length; at += 64)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(memory.AsSpan(at), heap + (uint)at);
        }

        var sweep = guest.Sweep();
        var found = await sweep.FindPointersAsync(
            new GuestScanRange(GuestSweepT.Guest.Data, GuestSweepT.Guest.DataBytes), heap + 0x1000, [new PointerWindow(0, 0x1000)], 3, []);
        Assert(found.Bases.Count > 0, "The search of the round found nothing.");
    }

    private static void Repeat(string what, Action work)
    {
        work();
        work();
        Settle();
        var (memory, handles) = (GC.GetTotalMemory(forceFullCollection: true), Handles());
        for (var round = 0; round < Rounds; round++)
        {
            work();
        }

        Settle();
        var grown = GC.GetTotalMemory(forceFullCollection: true) - memory;
        var opened = Handles() - handles;
        Assert(grown <= Allowed, $"{what}: {grown / 1024} KiB more managed memory after {Rounds} rounds.");
        Assert(opened <= AllowedHandles, $"{what}: {opened} more handles after {Rounds} rounds.");
        Console.WriteLine($"  {what}: memory {grown / 1024:+0;-0;0} KiB, handles {opened:+0;-0;0}");
    }

    private static int Handles()
    {
        using var process = Process.GetCurrentProcess();
        return process.HandleCount;
    }

    private static void Settle()
    {
        for (var round = 0; round < 3; round++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }
    }
}
