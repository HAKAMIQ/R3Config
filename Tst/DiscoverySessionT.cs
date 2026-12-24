using System.IO;
using System.Windows.Threading;
using R3Config.Lang;
using R3Config.PineHelper;
using R3Config.Svc.Discovery;
using R3Config.Vm;

namespace R3Config.Tests;

// What a discovery window leaves behind when it closes: the search of the boot
// that still runs, and the pointer chains that only a later boot can confirm.
// Synthetic games and logs in an isolated folder.
internal static class DiscoverySessionT
{
    private const uint LaterHeap = 0x3080_0000;

    public static void Run(Dispatcher dispatcher, string root)
    {
        var problems = new List<string>();
        void Check(bool condition, string message)
        {
            if (!condition)
            {
                problems.Add(message);
            }
        }

        ClosedAndOpened(dispatcher, Path.Combine(root, "session-window"), Check);
        PointerButton(dispatcher, Path.Combine(root, "session-pointers"), Check);
        CutList(dispatcher, Path.Combine(root, "session-cut"), Check);
        ProgramRestart(dispatcher, Path.Combine(root, "session-restart"), Check);
        ClosedWhileSearching(dispatcher, Path.Combine(root, "session-busy"), Check);
        LeftBehind(dispatcher, Path.Combine(root, "session-left"), Check);
        Check(Reopened(dispatcher, Path.Combine(root, "session-again")), "Twenty windows in one boot keep one search.");
        TestAssert.Assert(problems.Count == 0, "Discovery session:" + Environment.NewLine + string.Join(Environment.NewLine, problems));
        Console.WriteLine("Discovery session PASS: closed window, later boot and pointer search.");
    }

    // The window is closed and opened while the game runs on, then the game is
    // started again and the window is another one.
    private static void ClosedAndOpened(Dispatcher dispatcher, string root, Action<bool, string> check)
    {
        using var world = new World(root);
        var live = world.Live();
        var first = World.Open(dispatcher, live);
        world.Isolate(dispatcher, first);
        var address = first.Candidates.Single().Address;
        first.Close();

        var second = World.Open(dispatcher, live);
        check(second.HasTrace && second.Candidates.SingleOrDefault()?.Address == address && second.Selected?.Address == address,
            "The search of the running boot is still there after the window was closed: " + second.Status);
        second.Close();

        world.Restart(LaterHeap);
        var third = World.Open(dispatcher, live);
        check(!third.HasTrace && third.Candidates.Length == 0, "Nothing of the ended boot is shown in the next one.");
        world.Isolate(dispatcher, third);
        check(Confirmed(third.AnalysisStatus), "A chain of the earlier window is confirmed by the next boot: " + third.AnalysisStatus);
        third.Close();
    }

    // The button that only looks for pointers finds the same chains as the
    // analysis, so the next boot can confirm them too.
    private static void PointerButton(Dispatcher dispatcher, string root, Action<bool, string> check)
    {
        using var world = new World(root);
        var vm = World.Open(dispatcher, world.Live());
        vm.Operand = "30";
        CheatDiscoveryVmT.Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
        vm.Selected = vm.Candidates.Single(row => row.Address == world.Game.Ammo);
        vm.PointerCmd.Execute(null);
        NclEvidenceDialogT.Pump(dispatcher, vm.Operation);
        check(vm.Pointers.Length > 0, "The button finds pointers: " + vm.Status);

        world.Restart(LaterHeap);
        NclEvidenceDialogT.Pump(dispatcher, vm.ObserveAsync());
        vm.ConnectCmd.Execute(null);
        world.Isolate(dispatcher, vm);
        check(Confirmed(vm.AnalysisStatus), "Chains found with the button are known in the next boot: " + vm.AnalysisStatus);
        vm.PointerCmd.Execute(null);
        NclEvidenceDialogT.Pump(dispatcher, vm.Operation);
        check(Confirmed(vm.Status), "The button names confirmed chains, not chains of this session only: " + vm.Status);
        vm.Close();
    }

    // R3Config itself was closed: only the file can confirm the chain.
    private static void ProgramRestart(Dispatcher dispatcher, string root, Action<bool, string> check)
    {
        using var world = new World(root);
        var store = new PointerChainStore(Path.Combine(root, "store"));
        var vm = World.Open(dispatcher, world.Live(store));
        world.Isolate(dispatcher, vm);
        check(!Confirmed(vm.AnalysisStatus), "One boot is not confirmed: " + vm.AnalysisStatus);
        vm.Close();

        // The same boot again, in another program.
        vm = World.Open(dispatcher, world.Live(store));
        check(!vm.HasTrace, "A search does not outlive the program.");
        vm.Operand = "29";
        CheatDiscoveryVmT.Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
        check(vm.Candidates.Length == 1 && !Confirmed(vm.AnalysisStatus), "A boot never confirms itself through the file: " + vm.AnalysisStatus);
        vm.Close();

        world.Restart(LaterHeap);
        var path = store.PathOf(world.Game.Key, CheatProvenance.SyntheticFixture);
        var saved = File.ReadAllBytes(path);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            vm = World.Open(dispatcher, world.Live(store));
            world.Isolate(dispatcher, vm);
            check(vm.AnalysisStatus.Contains(UiText.GetText("Discovery.Chains.Unread"), StringComparison.Ordinal) && !Confirmed(vm.AnalysisStatus),
                "Saved chains that cannot be read are reported: " + vm.AnalysisStatus);
        }

        check(File.ReadAllBytes(path).AsSpan().SequenceEqual(saved), "A file that could not be read is not replaced.");
        vm.AnalyzeCmd.Execute(null);
        NclEvidenceDialogT.Pump(dispatcher, vm.Operation);
        check(Confirmed(vm.AnalysisStatus), "The file confirms the chain once it can be read: " + vm.AnalysisStatus);
        vm.Close();
        check(store.Load(world.Game.Key, CheatProvenance.SyntheticFixture, out _).Chains.Any(item => item.Confirmed),
            "The confirmed chain is saved.");
        check(store.Load(world.Game.Key, CheatProvenance.Field, out _).Count == 0 &&
              store.Load(world.Game.Key with { AppVersion = "01.01" }, CheatProvenance.SyntheticFixture, out _).Count == 0,
            "Another version and a real session have their own chains.");
    }

    // The window is closed in the middle of a scan: the result before it stays,
    // and the search goes on from there.
    private static void ClosedWhileSearching(Dispatcher dispatcher, string root, Action<bool, string> check)
    {
        using var world = new World(root);
        var live = world.Live();
        var vm = World.Open(dispatcher, live);
        vm.Goal = vm.Goals.Single(item => item.Goal == DiscoveryGoal.Ammo);
        vm.Operand = "30";
        CheatDiscoveryVmT.Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
        var before = vm.Candidates.Select(row => row.Address).ToArray();
        world.Game.Shoot();
        vm.Filter = vm.Filters.Single(item => item.Kind == MemoryScanKind.Decreased);
        vm.NextCmd.Execute(null);
        var operation = vm.Operation;
        vm.Close();
        var next = new CheatDiscoveryVm(live);
        NclEvidenceDialogT.Pump(dispatcher, operation);
        NclEvidenceDialogT.Pump(dispatcher, next.ObserveAsync());
        next.ConnectCmd.Execute(null);
        check(next.Goal.Goal == DiscoveryGoal.Ammo && next.Candidates.Select(row => row.Address).SequenceEqual(before) && before.Length > 1,
            "A scan that the window ended leaves the result before it: " + next.Status);
        CheatDiscoveryVmT.Scan(dispatcher, next, MemoryScanKind.Decreased);
        check(next.Candidates.SingleOrDefault()?.Address == world.Game.Ammo && next.DraftText.Length > 0,
            $"The search goes on in the next window: {next.Status} {next.ErrorDetail} {next.AnalysisStatus}");
        next.Close();
    }

    // What must not come back: a search the user ended, one that was too large,
    // and the write check of a process whose number was given to another.
    private static void LeftBehind(Dispatcher dispatcher, string root, Action<bool, string> check)
    {
        using var world = new World(root);
        var live = world.Live();
        var vm = World.Open(dispatcher, live);
        world.Isolate(dispatcher, vm);
        vm.NewCmd.Execute(null);
        vm.Close();
        vm = World.Open(dispatcher, live);
        check(!vm.HasTrace && vm.Status == UiText.GetText("Discovery.Ready"), "A search the user ended does not come back: " + vm.Status);
        world.Game.Shoot();
        vm.Operand = "28";
        CheatDiscoveryVmT.Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
        live.Keep.MaxSearchBytes = 0;
        vm.Close();
        vm = World.Open(dispatcher, live);
        check(!vm.HasTrace && vm.Status == UiText.GetText("Discovery.Live.TooLarge"), "A result that was too large to keep is named: " + vm.Status);
        vm.Close();

        var launched = DateTime.UtcNow;
        var watch = new WatchBoot(4242, 2345, launched);
        GuestBootIdentity Boot(int id, DateTime started) => new(id, started, 0, string.Empty);
        check(watch.IsOf(Boot(4242, launched.AddMilliseconds(-300))) && !watch.IsOf(Boot(4243, launched)) &&
              !watch.IsOf(Boot(4242, launched.AddMinutes(5))), "The write check belongs to the process that was started for it.");
    }

    private static bool Reopened(Dispatcher dispatcher, string root)
    {
        using var world = new World(root);
        var live = world.Live();
        var windows = Enumerable.Range(0, 21).Select(round => OneWindow(dispatcher, world, live, round == 0)).ToArray();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        // The kept search must not hold the window it came from. The last one
        // can still be reachable from its finished work.
        var alive = string.Join(',', windows.Take(20).Select((window, at) => (window, at)).Where(item => item.window.Model.IsAlive).Select(item => item.at));
        Console.WriteLine($"  reopened windows still in memory: [{alive}] of 20");
        return alive.Length == 0 && windows.All(window => window.Address == world.Game.Ammo);
    }

    // Not inlined, so that no local of the caller keeps the window alive.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (WeakReference Model, uint? Address) OneWindow(Dispatcher dispatcher, World world, DiscoveryLive live, bool search)
    {
        var vm = World.Open(dispatcher, live);
        if (search)
        {
            world.Isolate(dispatcher, vm);
        }

        var address = vm.Candidates.SingleOrDefault()?.Address;
        vm.Close();
        return (new WeakReference(vm), address);
    }

    // More chains than the list shows: both texts say where the list ends.
    private static void CutList(Dispatcher dispatcher, string root, Action<bool, string> check)
    {
        using var world = new World(root);
        world.Game.AddRoots(300);
        var vm = World.Open(dispatcher, world.Live());
        world.Isolate(dispatcher, vm);
        check(vm.Pointers.Length == 200 && vm.AnalysisStatus.Contains("200", StringComparison.Ordinal),
            $"The analysis says that {vm.Pointers.Length} chains are only a part: {vm.AnalysisStatus}");
        vm.PointerCmd.Execute(null);
        NclEvidenceDialogT.Pump(dispatcher, vm.Operation);
        check(vm.Pointers.Length == 200 && vm.Status.Contains("200", StringComparison.Ordinal),
            $"The button says that {vm.Pointers.Length} chains are only a part: {vm.Status}");
        vm.Close();
    }

    private static bool Confirmed(string text)
    {
        var parts = UiText.GetText("Discovery.Analysis.Confirmed").Split("{0}")[1].Split("{1}");
        return text.Contains(parts[0], StringComparison.Ordinal) && text.Contains(parts[1], StringComparison.Ordinal);
    }

    // One emulator folder whose game can be started again elsewhere in memory.
    private sealed class World : IDisposable
    {
        private readonly string _root;
        private readonly string _log;
        private FakePineServer _server;
        private int _boots;
        private GuestEmulator _emulator;

        public World(string root)
        {
            _root = root;
            _log = Path.Combine(root, "log", "RPCS3.log");
            Directory.CreateDirectory(Path.Combine(root, "log"));
            Directory.CreateDirectory(Path.Combine(root, "config"));
            (Game, _server, _emulator) = Start(0x3000_0000);
        }

        public SyntheticGame Game { get; private set; }

        public DiscoveryLive Live(PointerChainStore? store = null) => new(
            () => [_emulator], port => port == _server.Port, Path.Combine(AppContext.BaseDirectory, "R3PineHelper.exe"), CheatProvenance.SyntheticFixture, store);

        public void Restart(uint heap)
        {
            Stop();
            (Game, _server, _emulator) = Start(heap);
        }

        public static CheatDiscoveryVm Open(Dispatcher dispatcher, DiscoveryLive live)
        {
            var vm = new CheatDiscoveryVm(live);
            NclEvidenceDialogT.Pump(dispatcher, vm.ObserveAsync());
            TestAssert.Assert(vm.ConnectCmd.CanRun(null), "The running game is offered: " + vm.SourceNote);
            vm.ConnectCmd.Execute(null);
            TestAssert.Assert(vm.Connected, "Consent opens the session: " + vm.Status);
            return vm;
        }

        // The ammunition by its number, fired once.
        public void Isolate(Dispatcher dispatcher, CheatDiscoveryVm vm)
        {
            if (vm.HasTrace)
            {
                vm.NewCmd.Execute(null);
            }

            vm.Operand = "30";
            CheatDiscoveryVmT.Scan(dispatcher, vm, MemoryScanKind.Exact, first: true);
            Game.Shoot();
            vm.Operand = "29";
            CheatDiscoveryVmT.Scan(dispatcher, vm, MemoryScanKind.Exact);
            TestAssert.Assert(vm.Candidates.Single().Address == Game.Ammo && vm.AnalysisStatus.Length > 0,
                $"The ammunition is isolated and analysed: {vm.Status} {vm.ErrorDetail}");
        }

        public void Dispose() => Stop();

        private (SyntheticGame Game, FakePineServer Server, GuestEmulator Emulator) Start(uint heap)
        {
            var game = new SyntheticGame(heap);
            // Its loop must not depend on the dispatcher that waits for it.
            var server = Task.Run(() => new FakePineServer()).GetAwaiter().GetResult();
            game.Attach(server);
            _boots++;
            File.WriteAllText(_log, Boot(game, $"0:00:0{_boots}.000000"));
            File.WriteAllText(Path.Combine(_root, "config", "ipc.yml"), $"IPC Server enabled: true\nIPC Port: {server.Port}\n");
            return (game, server, new GuestEmulator(4242 + _boots, DateTime.UtcNow.AddMinutes(-1), _root));
        }

        // The objects of the game are allocated while it runs, so only a
        // pointer leads to them from the executable's own data.
        private static string Boot(SyntheticGame game, string time)
        {
            string Segment(uint start, string flags) =>
                $"{time} ppu_loader: ** Segment: p_type=0x1, p_vaddr=0x{start:x}, p_filesz=0x1000, p_memsz=0x1000, flags={flags}\n";
            return "0:00:00.000000 RPCS3 v0.0.0-fake synthetic log\n" + time + " SYS: Title: Synthetic Title\n" +
                   time + " SYS: Serial: " + game.Key.Serial + "\n" + time + " SYS: Version: APP_VER=" + game.Key.AppVersion + " VERSION=09.99\n" +
                   Segment(SyntheticGame.CodeStart, "0x400005") + Segment(SyntheticGame.ModuleStart, "0x600006") +
                   time + " ppu_loader: PPU executable hash: PPU-" + game.Key.PpuHash + " (<- 15)\n" +
                   $"0:00:10.000000 {{PPU[0x1000000] Thread (main_thread) [0x0001]}} sys_memory: sys_memory_allocate(): Allocated 0x{game.Heap:x} address (size=0x10000)\n" +
                   "0:01:00.000000 {PPU[0x1000000] Thread (main_thread) [0x0001]} sys_fs: synthetic event\n";
        }

        private void Stop()
        {
            var server = _server;
            Task.Run(() => server.DisposeAsync().AsTask()).GetAwaiter().GetResult();
        }
    }
}
