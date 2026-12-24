using System.IO;
using System.Windows.Threading;
using R3Config.Application;
using R3Config.Lang;
using R3Config.Mdl;
using R3Config.Svc.Discovery;
using R3Config.Vm;

namespace R3Config.Tests;

// Starting a game from the discovery window, from the click to the checked
// identity, on a synthetic emulator. No process is started and nothing is
// connected before the user agrees.
internal static class DiscoveryLaunchT
{
    internal const int Emulator = 4242;
    internal const string Wanted = "BLUS97001";
    internal const string Second = "NPUB97002";

    public static void Run(Dispatcher dispatcher, string root)
    {
        StartAndConnect(dispatcher, Path.Combine(root, "launch"));
        WrongGame(dispatcher, Path.Combine(root, "launch-wrong"));
        AlreadyRunning(dispatcher, Path.Combine(root, "launch-running"));
        NotStarted(dispatcher, Path.Combine(root, "launch-failed"));
        WithoutHost(dispatcher, Path.Combine(root, "launch-none"));
        ForTheCheck(dispatcher, Path.Combine(root, "launch-watch"));
    }

    // Only the process that this window started for the check offers it.
    private static void ForTheCheck(Dispatcher dispatcher, string root)
    {
        var world = new World(root) { Listening = true, Result = World.Started with { WatchPort = 41234 } };
        world.Expect(dispatcher, DiscoveryGameState.Choose, launch: true);
        world.Vm.ForWatch = true;
        world.Vm.LaunchCmd.Execute(null);
        Assert(world.Watched.SequenceEqual([true]), "The option reaches the launch.");
        world.Start(Emulator);
        world.Log(Boot(Wanted));
        world.Expect(dispatcher, DiscoveryGameState.Running, launch: false);
        world.Vm.ConnectCmd.Execute(null);
        Assert(world.Vm.Connected && world.Vm.WatchReady, "The started game can be checked.");
        world.Running.Clear();
        world.Expect(dispatcher, DiscoveryGameState.Choose, launch: true);
        Assert(!world.Vm.WatchReady, "The check ends with its game.");
        world.Start(Emulator + 1);
        world.Expect(dispatcher, DiscoveryGameState.Running, launch: false);
        world.Vm.ConnectCmd.Execute(null);
        Assert(world.Vm.Connected && !world.Vm.WatchReady, "Another process has no check.");
        world.Vm.Close();
    }

    private static void StartAndConnect(Dispatcher dispatcher, string root)
    {
        var world = new World(root);
        var vm = world.Vm;
        Assert(vm.ShowLauncher && !vm.LaunchCmd.CanRun(null), "Nothing can be started before RPCS3 was looked for.");
        world.Folder = null;
        world.Expect(dispatcher, DiscoveryGameState.NoPath, launch: false);
        world.Folder = root;
        world.IsScanning = true;
        world.Expect(dispatcher, DiscoveryGameState.Scanning, launch: false);
        world.IsScanning = false;
        var games = world.List.ToArray();
        world.List.Clear();
        world.Expect(dispatcher, DiscoveryGameState.NoGames, launch: false);
        world.List.AddRange(games);
        world.Ipc(enabled: false);
        world.Expect(dispatcher, DiscoveryGameState.IpcOff, launch: false);
        world.Ipc(enabled: true);
        world.Expect(dispatcher, DiscoveryGameState.Choose, launch: true);
        Assert(vm.Games.Length == 2 && vm.SelectedGame?.Game.Serial == Wanted && vm.CanChooseGame, "Disc and installed games are offered with the main window's choice.");

        vm.SelectedGame = vm.Games.Single(item => item.Game.Serial == Second);
        Assert(world.Selected?.Serial == Second, "The choice is the main window's own.");
        vm.SelectedGame = vm.Games.Single(item => item.Game.Serial == Wanted);
        vm.LaunchCmd.Execute(null);
        Assert(world.Launches.SequenceEqual([Wanted]) && vm.GameState == DiscoveryGameState.Loading && !vm.LaunchCmd.CanRun(null) &&
               !vm.CanChooseGame && !vm.ConnectCmd.CanRun(null) && !vm.FirstCmd.CanRun(null), "One click starts one game and offers nothing yet: " + vm.GameStatus);
        vm.LaunchCmd.Execute(null);
        Assert(world.Launches.Count == 1, "A second start is refused while the first is loading.");

        // The process is not listed at once, then runs without a game, then names it.
        world.Expect(dispatcher, DiscoveryGameState.Loading, launch: false);
        world.Start(Emulator);
        world.Log(string.Empty);
        world.Expect(dispatcher, DiscoveryGameState.Loading, launch: false);
        Assert(vm.SourceNote == UiText.GetText("Discovery.Live.GameStarting"), "A start is not reported as RPCS3 without a game: " + vm.SourceNote);
        world.Log(Boot(Wanted, hash: false));
        world.Expect(dispatcher, DiscoveryGameState.Loading, launch: false);
        world.Clock.Advance(TimeSpan.FromSeconds(100));
        world.Expect(dispatcher, DiscoveryGameState.Slow, launch: false);
        world.Log(Boot(Wanted));
        world.Expect(dispatcher, DiscoveryGameState.Running, launch: false);
        Assert(vm.GameStatus.Contains(Wanted, StringComparison.Ordinal) && vm.GameStatus.Contains("01.00", StringComparison.Ordinal) && !vm.Connected,
            "The running game is named by its own log and still not connected: " + vm.GameStatus);
        Assert(!vm.ConnectCmd.CanRun(null), "A silent server offers no connection.");
        world.Listening = true;
        world.Expect(dispatcher, DiscoveryGameState.Running, launch: false);
        Assert(vm.ConnectCmd.CanRun(null) && !vm.FirstCmd.CanRun(null), "The connection waits for the user.");
        vm.ConnectCmd.Execute(null);
        // The launcher stays on screen while the game runs, disabled, with the
        // reason in words. Hiding it read as "this window cannot start a game".
        Assert(vm.Connected && vm.FirstCmd.CanRun(null) && vm.ShowLauncher && !vm.LaunchCmd.CanRun(null) && vm.LaunchHint.Length > 0,
            "After consent the search is offered and the launcher explains itself: " + vm.Status + " / " + vm.LaunchHint);

        // Closing the game ends the session and allows the next start.
        world.Running.Clear();
        world.Expect(dispatcher, DiscoveryGameState.Choose, launch: true);
        Assert(!vm.Connected && vm.ShowLauncher && vm.Status == UiText.GetText("Discovery.Live.Ended") && world.Refreshes >= 2,
            "The ended session is withdrawn: " + vm.Status);
    }

    private static void WrongGame(Dispatcher dispatcher, string root)
    {
        var world = new World(root) { Listening = true };
        world.Expect(dispatcher, DiscoveryGameState.Choose, launch: true);
        world.Vm.LaunchCmd.Execute(null);
        world.Start(Emulator);
        world.Log(Boot(Second));
        world.Expect(dispatcher, DiscoveryGameState.Mismatch, launch: false);
        Assert(!world.Vm.ConnectCmd.CanRun(null), "A started process that runs another game is not connected.");

        // The same game in a process this window did not start is an ordinary
        // running game, not the started one.
        world.Running.Clear();
        world.Start(Emulator + 1);
        world.Expect(dispatcher, DiscoveryGameState.Other, launch: false);
        Assert(world.Vm.ConnectCmd.CanRun(null), "The user may still read the game they started.");
    }

    private static void AlreadyRunning(Dispatcher dispatcher, string root)
    {
        var world = new World(root) { Listening = true };
        world.Start(Emulator);
        world.Log(string.Empty);
        world.Expect(dispatcher, DiscoveryGameState.EmulatorOpen, launch: false);
        world.Log(Boot(Wanted));
        world.Expect(dispatcher, DiscoveryGameState.Running, launch: false);
        Assert(world.Vm.ConnectCmd.CanRun(null), "The running session of the wanted game is used.");

        // RPCS3 goes on writing the same log when it boots another game.
        world.Append(Boot(Second));
        world.Expect(dispatcher, DiscoveryGameState.Other, launch: false);
        world.Vm.LaunchCmd.Execute(null);
        Assert(world.Launches.Count == 0 && world.Running.Count == 1, "Nothing is started beside a running RPCS3 and nothing is closed.");
    }

    private static void NotStarted(Dispatcher dispatcher, string root)
    {
        var world = new World(root);
        world.Expect(dispatcher, DiscoveryGameState.Choose, launch: true);
        world.Result = null;
        world.Vm.LaunchCmd.Execute(null);
        Assert(world.Vm.GameState == DiscoveryGameState.Choose && world.Vm.LaunchCmd.CanRun(null), "A declined start leaves everything as it was.");
        world.Result = new GameLaunchResult(false, GameLaunchError.LaunchFailed, Detail: "synthetic failure");
        world.Vm.LaunchCmd.Execute(null);
        Assert(world.Vm.Status.Contains("synthetic failure", StringComparison.Ordinal) && world.Vm.LaunchCmd.CanRun(null), "A failed start is named: " + world.Vm.Status);

        // Never seen: given up after the grace only. Seen and gone: at once.
        world.Result = World.Started;
        world.Vm.LaunchCmd.Execute(null);
        world.Expect(dispatcher, DiscoveryGameState.Loading, launch: false);
        world.Clock.Advance(TimeSpan.FromSeconds(20));
        world.Expect(dispatcher, DiscoveryGameState.Closed, launch: true);
        world.Vm.LaunchCmd.Execute(null);
        world.Start(Emulator);
        world.Log(string.Empty);
        world.Expect(dispatcher, DiscoveryGameState.Loading, launch: false);
        world.Running.Clear();
        world.Expect(dispatcher, DiscoveryGameState.Closed, launch: true);
        Assert(world.Launches.Count == 4, "Every start came from its own click.");

        // An RPCS3 that stays open after its game is not a loading game.
        world.Vm.LaunchCmd.Execute(null);
        world.Start(Emulator);
        world.Log(Boot(Wanted));
        world.Expect(dispatcher, DiscoveryGameState.Running, launch: false);
        world.Log(string.Empty);
        world.Expect(dispatcher, DiscoveryGameState.EmulatorOpen, launch: false);
    }

    private static void WithoutHost(Dispatcher dispatcher, string root)
    {
        var world = new World(root);
        var vm = new CheatDiscoveryVm(world.Live());
        NclEvidenceDialogT.Pump(dispatcher, vm.ObserveAsync());
        Assert(!vm.ShowLauncher && !vm.LaunchCmd.CanRun(null) && vm.GameStatus.Length == 0, "Without the main window there is no launcher.");
    }

    internal static string Boot(string serial, bool hash = true) =>
        "0:00:01.000000 SYS: Title: Title " + serial + "\n0:00:01.000000 SYS: Serial: " + serial + "\n" +
        "0:00:01.000000 SYS: Version: APP_VER=01.00 VERSION=01.00\n" +
        "0:00:01.000000 ppu_loader: ** Segment: p_type=0x1, p_vaddr=0xb50000, p_filesz=0x10, p_memsz=0x1000, flags=0x600006\n" +
        (hash ? "0:00:01.000000 ppu_loader: PPU executable hash: PPU-" + new string('a', 40) + " (<- 15)\n" : string.Empty);

    private static void Assert(bool condition, string message) => TestAssert.Assert(condition, message);

    internal sealed class World : IDiscoveryLaunchHost
    {
        private readonly string _root;

        public World(string root)
        {
            _root = root;
            Folder = root;
            Directory.CreateDirectory(Path.Combine(root, "log"));
            Directory.CreateDirectory(Path.Combine(root, "config"));
            Ipc(enabled: true);
            List.Add(Game(Wanted));
            List.Add(Game(Second));
            Selected = List[0];
            Vm = new CheatDiscoveryVm(Live(), this) { Clock = Clock };
        }

        public static GameLaunchResult Started { get; } = new(true, GameLaunchError.None, ProcessId: Emulator);

        public CheatDiscoveryVm Vm { get; }

        public StepClock Clock { get; } = new();

        public List<GameVm> List { get; } = [];

        public List<GuestEmulator> Running { get; } = [];

        public List<string> Launches { get; } = [];

        public GameLaunchResult? Result { get; set; } = Started;

        public bool Listening { get; set; }

        public bool IsScanning { get; set; }

        public int Refreshes { get; private set; }

        public string? Folder { get; set; }

        public GameVm? Selected { get; set; }

        string? IDiscoveryLaunchHost.EmulatorFolder => Folder;

        bool IDiscoveryLaunchHost.Scanning => IsScanning;

        IReadOnlyList<GameVm> IDiscoveryLaunchHost.Games => List;

        bool IDiscoveryLaunchHost.CanSelect => true;

        bool IDiscoveryLaunchHost.CanLaunch => Folder is not null && Selected is not null;

        public List<bool> Watched { get; } = [];

        GameLaunchResult? IDiscoveryLaunchHost.Launch(bool forWatch)
        {
            Watched.Add(forWatch);
            Launches.Add(Selected!.Serial);
            return Result;
        }

        void IDiscoveryLaunchHost.Refresh() => Refreshes++;

        public DiscoveryLive Live() => new(
            () => [.. Running], _ => Listening, Path.Combine(AppContext.BaseDirectory, "R3PineHelper.exe"), CheatProvenance.SyntheticFixture);

        public void Ipc(bool enabled) => File.WriteAllText(
            Path.Combine(_root, "config", "ipc.yml"), $"IPC Server enabled: {(enabled ? "true" : "false")}\nIPC Port: 28012\n");

        public void Start(int process) => Running.Add(new GuestEmulator(process, DateTime.UtcNow.AddMinutes(-1), _root));

        public void Log(string boot) => File.WriteAllText(
            Path.Combine(_root, "log", "RPCS3.log"), "0:00:00.000000 RPCS3 v0.0.0-fake synthetic log\n" + boot);

        public void Append(string boot) => File.AppendAllText(Path.Combine(_root, "log", "RPCS3.log"), boot);

        public void Expect(Dispatcher dispatcher, DiscoveryGameState state, bool launch)
        {
            NclEvidenceDialogT.Pump(dispatcher, Vm.ObserveAsync());
            Assert(Vm.GameState == state && Vm.LaunchCmd.CanRun(null) == launch && (Vm.GameStatus.Length > 0) == (state != DiscoveryGameState.None),
                $"Expected {state}, launch {launch}: {Vm.GameState}, {Vm.LaunchCmd.CanRun(null)}, {Vm.GameStatus}");
        }

        internal static GameVm Game(string serial) => new(
            new Rpcs3GameDescriptor(serial, "Title " + serial, string.Empty, "01.00", null, null),
            null,
            new RecSum(serial, 0, 0, 0, 0, 0, 0, []),
            serial,
            "Title " + serial,
            true);
    }

    internal sealed class StepClock : TimeProvider
    {
        private long _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _now;

        public void Advance(TimeSpan time) => _now += time.Ticks;
    }
}
