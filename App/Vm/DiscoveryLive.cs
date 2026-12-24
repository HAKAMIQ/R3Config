using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using R3Config.Svc;
using R3Config.Svc.Discovery;

namespace R3Config.Vm;

// The running game for the discovery window. Observing reads the process list,
// the emulator's log and its IPC settings. Memory is read only by the session
// that Connect returns, after the user agreed in the window.
internal sealed class DiscoveryLive(
    Func<IReadOnlyList<GuestEmulator>> emulators,
    Func<int, bool> listening,
    string helper,
    CheatProvenance provenance = CheatProvenance.Field,
    PointerChainStore? store = null)
{
    private readonly GuestLiveGameReader _reader = new(emulators, listening);

    // What one window leaves to the next.
    public DiscoveryKeep Keep { get; } = new(store);

    public static DiscoverySource Waiting { get; } = new(null, default, "Field", "FieldNote");

    public static DiscoveryLive Create() => new(
        Emulators,
        Listening,
        Path.Combine(AppContext.BaseDirectory, "R3PineHelper.exe"),
        store: new PointerChainStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "R3Config", "discovery")));

    public GuestLiveObservation Observe() => _reader.Observe();

    // What the IPC settings of an RPCS3 folder say. Unreadable counts as off.
    public static bool IpcEnabled(string folder)
    {
        try
        {
            return GuestLiveGameReader.IpcEnabled(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Null when the read-only helper is not installed beside the program.
    public DiscoverySource? Connect(GuestLiveGame game, int port)
    {
        if (!File.Exists(helper))
        {
            return null;
        }

        // Called only by the window's consent button, so the click is the decision.
        var authorization = GuestFieldAuthorization.FromOwner(GuestFieldAuthorization.Phrase);
        (int? ProcessId, DateTime StartedUtc)? Running() =>
            emulators().Any(item => item.ProcessId == game.Boot.ProcessId && item.StartedUtc == game.Boot.ProcessStartedUtc)
                ? (game.Boot.ProcessId, game.Boot.ProcessStartedUtc)
                : null;
        return new DiscoverySource(
            new GuestSnapshotSession(
                new GuestSnapshotHelper(helper, port),
                new GuestLogBootProbe(game.LogPath, game.Key.Serial, game.Key.AppVersion, Running),
                new GuestSnapshotRequest(game.Key, GuestSnapshotRules.Fit(game.Data)),
                provenance,
                authorization),
            game.Data[0],
            "Field",
            "FieldNote",
            new GuestLogMemoryMap(game.LogPath, game.Boot, game.Data))
        {
            StaticData = game.Data,
            Code = game.Code,
            PatchesApplied = game.PatchesApplied
        };
    }

    // The read-only watch of one boot that R3Config started for it.
    public IWriterWatch? Watch(int gdbPort) => File.Exists(helper) ? new WriterWatchHelper(helper, gdbPort) : null;

    private static List<GuestEmulator> Emulators()
    {
        var found = new List<GuestEmulator>();
        foreach (var process in Process.GetProcessesByName("rpcs3"))
        {
            using (process)
            {
                try
                {
                    if (Path.GetDirectoryName(ProcessImagePath.TryRead(process)) is { } folder)
                    {
                        found.Add(new GuestEmulator(process.Id, process.StartTime.ToUniversalTime(), folder));
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // It ended, or Windows does not let this user inspect it.
                }
            }
        }

        return found;
    }

    // Reads the system's table of listening ports; it opens no connection.
    private static bool Listening(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
                .Any(end => end.Port == port && (IPAddress.IsLoopback(end.Address) || end.Address.Equals(IPAddress.Any)));
        }
        catch (NetworkInformationException)
        {
            return false;
        }
    }
}
