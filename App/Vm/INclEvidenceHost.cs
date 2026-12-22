using R3Config.Mdl;

namespace R3Config.Vm;

// What the modal NCL dialog may use from the main window while it is open.
// Every member forwards an existing capability: the dialog owns no launch,
// capture or analysis logic of its own, and the host decides eligibility.
public interface INclEvidenceHost
{
    // Analysis or fingerprint capture is running: the dialog must not be
    // edited or closed while the game list is being rebuilt.
    bool IsBusy { get; }

    bool IsRpcs3Running { get; }

    // A fresh look at the RPCS3 process, for the dialog's live evidence
    // reader: the cached IsRpcs3Running only follows window activation. It may
    // also update the host's own running state.
    NclRunningState QueryRunning();

    // The host commands act on its selected game: true only while that is
    // exactly this serial and version.
    bool IsBoundTo(string serial, string? version);

    // The current descriptor of one exact serial + version, or null when it is
    // gone or not unique after a game-list rebuild.
    Rpcs3GameDescriptor? FindGame(string serial, string? version);

    bool ShowLaunch { get; }

    bool ShowCapture { get; }

    bool ShowRefresh { get; }

    string Hint { get; }

    string CaptureStatus { get; }

    RelayCmd LaunchCmd { get; }

    AsyncCmd CaptureCmd { get; }

    AsyncCmd RefreshCmd { get; }

    // Whether a selected cheat could use new executable/session evidence.
    // It only widens capture availability for a game without any fingerprint.
    void SetEvidenceDemand(bool demanded);

    // Launch/run/busy/capture state changed.
    event EventHandler? StateChanged;

    // An analysis finished: descriptors and the RPCS3 log may have changed.
    event EventHandler? EvidenceRefreshed;
}

// Whether RPCS3 is running now and, when known, when that process started.
// The start time is what rejects a log that predates the process.
public readonly record struct NclRunningState(
    bool Running,
    DateTime? StartedUtc)
{
    public int? ProcessId { get; init; }
}
