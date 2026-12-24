using R3Config.Lang;
using R3Config.Svc.Discovery;

namespace R3Config.Vm;

// What the window knows about the game it can start or that runs already.
internal enum DiscoveryGameState
{
    None,
    NoPath,
    Scanning,
    NoGames,
    IpcOff,
    Choose,
    EmulatorOpen,
    Loading,
    Slow,
    Running,
    Other,
    Mismatch,
    Closed
}

// Starting the chosen game from the window. It only starts: the running game
// is then found by the same observation as one the user started, and the
// connection still needs the user's consent. It never closes RPCS3.
internal sealed partial class CheatDiscoveryVm
{
    public sealed record GameChoice(GameVm Game)
    {
        public string Label { get; } = $"{Game.Title} ({Game.Serial})";

        public override string ToString() => Label;
    }

    // What this window started, until that process is gone.
    private sealed record StartedGame(string Serial, string Title, int ProcessId, long At);

    // A new process may not be visible to the first observation.
    private static readonly TimeSpan StartGrace = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan SlowStart = TimeSpan.FromSeconds(90);

    private readonly IDiscoveryLaunchHost? _host;
    private StartedGame? _started;
    private bool _startedSeen;
    private bool _startedRan;
    private bool _closedEarly;
    private bool _ipcOff;
    private bool _emulatorSeen;

    public RelayCmd LaunchCmd { get; }

    public GameChoice[] Games { get; private set; } = [];

    public GameChoice? SelectedGame
    {
        get => Games.FirstOrDefault(item => ReferenceEquals(item.Game, _host?.Selected));
        set
        {
            if (value is not null && _host is { } host && CanChooseGame)
            {
                host.Selected = value.Game;
                _closedEarly = false;
            }

            ShowGame();
        }
    }

    // The launcher stays on screen once the window has a host. It used to vanish
    // as soon as a game was seen, which read as "this window cannot start a
    // game" to the user. Now it is shown disabled and LaunchHint says why.
    public bool ShowLauncher => _host is not null;

    // Why the launch button cannot be pressed, in the user's own terms. Empty
    // while it can be pressed: the button is then its own answer.
    public string LaunchHint
    {
        get
        {
            if (_host is null || CanLaunch())
            {
                return string.Empty;
            }

            var reason = Busy ? "Busy"
                : SelectedGame is null ? "NoGame"
                : GameState switch
                {
                    DiscoveryGameState.Running or DiscoveryGameState.Other or DiscoveryGameState.Mismatch => "GameRunning",
                    DiscoveryGameState.EmulatorOpen => "EmulatorOpen",
                    DiscoveryGameState.Loading or DiscoveryGameState.Slow => "Starting",
                    DiscoveryGameState.NoPath => "NoPath",
                    DiscoveryGameState.Scanning => "Scanning",
                    DiscoveryGameState.NoGames => "NoGames",
                    DiscoveryGameState.IpcOff => "IpcOff",
                    _ => "Unavailable"
                };
            return Get("Launch.Hint." + reason);
        }
    }

    // Like the main window: the choice is fixed while RPCS3 runs.
    public bool CanChooseGame =>
        _host is { CanSelect: true } && _started is null && _seen?.State == GuestLiveState.NoEmulator;

    internal DiscoveryGameState GameState
    {
        get
        {
            if (_host is not { } host || _seen is not { } seen)
            {
                return DiscoveryGameState.None;
            }

            if (seen.Game is { } game)
            {
                return _started is { } started && !SameSerial(started.Serial, game.Key.Serial) ? DiscoveryGameState.Mismatch
                    : host.Selected is { } wanted && !SameSerial(wanted.Serial, game.Key.Serial) ? DiscoveryGameState.Other
                    : DiscoveryGameState.Running;
            }

            if (_started is { } waiting)
            {
                return Since(waiting) > SlowStart ? DiscoveryGameState.Slow : DiscoveryGameState.Loading;
            }

            return seen.State switch
            {
                GuestLiveState.GameStarting => DiscoveryGameState.Loading,
                GuestLiveState.SeveralEmulators => DiscoveryGameState.None,
                not GuestLiveState.NoEmulator => DiscoveryGameState.EmulatorOpen,
                _ when host.EmulatorFolder is null => DiscoveryGameState.NoPath,
                _ when host.Scanning => DiscoveryGameState.Scanning,
                _ when Games.Length == 0 => DiscoveryGameState.NoGames,
                _ when _ipcOff => DiscoveryGameState.IpcOff,
                _ when _closedEarly => DiscoveryGameState.Closed,
                _ => DiscoveryGameState.Choose
            };
        }
    }

    public string GameStatus
    {
        get
        {
            var state = GameState;
            var wanted = _started?.Title ?? _host?.Selected?.Title ?? string.Empty;
            return state == DiscoveryGameState.None
                ? string.Empty
                : UiText.Fmt(
                    "Discovery.Game." + state,
                    _seen?.Game?.Title ?? wanted,
                    state is DiscoveryGameState.Running ? _seen!.Game!.Key.Serial : wanted,
                    state is DiscoveryGameState.Running ? _seen!.Game!.Key.AppVersion : string.Empty);
        }
    }

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    // Only where the status asks for it. Without the window of RPCS3 its IPC
    // server cannot be turned on, so a game started like that could never be read.
    private bool CanLaunch() =>
        _host is { CanLaunch: true } && !Busy && !_closed && !Connected && SelectedGame is not null &&
        GameState is DiscoveryGameState.Choose or DiscoveryGameState.Closed;

    private void Launch()
    {
        if (!CanLaunch() || _host is not { Selected: { } game } host)
        {
            return;
        }

        _closedEarly = false;
        if (host.Launch(ForWatch) is { } result)
        {
            if (result.Started)
            {
                (_startedSeen, _startedRan) = (false, false);
                _started = new StartedGame(game.Serial, game.Title, result.ProcessId, Clock.GetTimestamp());
                if (_live is not null)
                {
                    _live.Keep.Watch = result.WatchPort > 0 ? new WatchBoot(result.ProcessId, result.WatchPort, DateTime.UtcNow) : null;
                }

                Status = Get("FieldSetup");
            }
            else
            {
                Status = UiText.Fmt("Discovery.Game.Failed", result.Detail ?? result.Error.ToString());
            }
        }

        ShowSource();
    }

    private TimeSpan Since(StartedGame started) => Clock.GetElapsedTime(started.At);

    // The IPC setting of the chosen RPCS3, read while it does not run.
    private bool ReadIpcOff() =>
        _host?.EmulatorFolder is { } folder && !DiscoveryLive.IpcEnabled(folder);

    // Follows the started process. Another process is not the started one even
    // when it runs the same game; it is then an ordinary running game.
    private void FollowStart(GuestLiveObservation seen)
    {
        if (_host is not { } host)
        {
            return;
        }

        var running = seen.State != GuestLiveState.NoEmulator;
        if (_started is { } started)
        {
            _startedSeen |= running;
            if (seen.Game is { } game)
            {
                _startedRan |= game.Boot.ProcessId == started.ProcessId && SameSerial(started.Serial, game.Key.Serial);
                if (game.Boot.ProcessId != started.ProcessId)
                {
                    _started = null;
                }
            }
            else if (_startedRan && seen.State == GuestLiveState.NoGame)
            {
                // The game ended and left RPCS3 open.
                _started = null;
            }
            else if (!running && (_startedSeen || Since(started) > StartGrace))
            {
                _closedEarly = !_startedRan;
                _started = null;
            }
        }

        if (running != _emulatorSeen)
        {
            _emulatorSeen = running;
            host.Refresh();
        }

        var games = host.Games;
        if (!games.SequenceEqual(Games.Select(item => item.Game)))
        {
            Games = [.. games.Select(game => new GameChoice(game))];
            OnChange(nameof(Games));
        }
    }

    private void ShowGame()
    {
        OnChange(nameof(GameStatus));
        OnChange(nameof(SelectedGame));
        OnChange(nameof(ShowLauncher));
        OnChange(nameof(LaunchHint));
        OnChange(nameof(CanChooseGame));
        LaunchCmd.RaiseCan();
        ConnectCmd.RaiseCan();
    }

    private static bool SameSerial(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase);
}
