using R3Config.Application;

namespace R3Config.Vm;

// What the discovery window needs to start a game: the main window's game list,
// its RPCS3 and its launch path. Everything is decided there.
internal interface IDiscoveryLaunchHost
{
    // The folder of the chosen RPCS3, or null while none is known.
    string? EmulatorFolder { get; }

    bool Scanning { get; }

    // The games this RPCS3 has, on disc and installed.
    IReadOnlyList<GameVm> Games { get; }

    // The main window's own selection. It cannot change while RPCS3 runs.
    GameVm? Selected { get; set; }

    bool CanSelect { get; }

    bool CanLaunch { get; }

    // Null when nothing was started: RPCS3 already ran or the user declined.
    // forWatch: a slower boot on which the writer of a value can be checked.
    GameLaunchResult? Launch(bool forWatch);

    // Reads again whether RPCS3 runs.
    void Refresh();
}
