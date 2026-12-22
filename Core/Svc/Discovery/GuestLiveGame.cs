using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace R3Config.Svc.Discovery;

public enum GuestLiveState
{
    NoEmulator,
    SeveralEmulators,
    NoLog,
    NoGame,
    GameStarting,
    NoDataRange,
    IpcDisabled,
    IpcSilent,
    Ready
}

public sealed record GuestEmulator(int ProcessId, DateTime StartedUtc, string Folder);

// The game that is running now, as its own emulator describes it. Nothing here
// comes from the game list, whose version can differ from the booted APP_VER.
public sealed record GuestLiveGame(
    string Title,
    GuestGameKey Key,
    GuestBootIdentity Boot,
    string LogPath,
    IReadOnlyList<GuestScanRange> Data)
{
    // Read-only PT_LOAD segments of the same executable, in whole 8-byte words.
    public IReadOnlyList<GuestScanRange> Code { get; init; } = [];

    // Patches that RPCS3 reported applying to this executable in this boot.
    public int PatchesApplied { get; init; }
}

public sealed record GuestLiveObservation(GuestLiveState State, GuestLiveGame? Game = null, int Port = 0);

// Finds the running game from the emulator process, its log and its saved IPC
// settings. It reads those files only: it connects to nothing and changes
// nothing. One observation at a time.
public sealed partial class GuestLiveGameReader(
    Func<IReadOnlyList<GuestEmulator>> emulators,
    Func<int, bool> listening)
{
    private const int TitleBytes = 4096;
    private const int MaxBootBytes = 4 * 1024 * 1024;
    private const int MaxIpcBytes = 64 * 1024;

    // Matches no title ID: the reader reports whichever game it finds.
    private const string AnySerial = "ANYSERIAL";

    private GuestEmulator? _emulator;
    private NclLiveSessionReader? _log;
    private GuestLiveGame? _game;

    public GuestLiveObservation Observe(CancellationToken cancellationToken = default)
    {
        var running = emulators();
        if (running.Count != 1)
        {
            return new GuestLiveObservation(running.Count == 0 ? GuestLiveState.NoEmulator : GuestLiveState.SeveralEmulators);
        }

        var emulator = running[0];
        try
        {
            return Observe(emulator, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new GuestLiveObservation(GuestLiveState.NoLog);
        }
    }

    // Whether the saved settings of an RPCS3 folder turn its IPC server on.
    public static bool IpcEnabled(string folder) => ReadIpc(folder).Enabled;

    private GuestLiveObservation Observe(GuestEmulator emulator, CancellationToken cancellationToken)
    {
        var path = Rpcs3LogLocator.PlainLogPaths(emulator.Folder)
            .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (path is null)
        {
            return new GuestLiveObservation(GuestLiveState.NoLog);
        }

        if (_log?.LogPath != path || _emulator != emulator)
        {
            _log = new NclLiveSessionReader(path, AnySerial, null, emulator.StartedUtc);
            _emulator = emulator;
            _game = null;
        }

        var log = _log.Update(cancellationToken);
        if (log.State == NclLiveSessionState.Error)
        {
            return new GuestLiveObservation(GuestLiveState.NoLog);
        }

        if (log.SessionStopped || log.BootOffset is not { } offset || log.Serial is not { } serial)
        {
            return new GuestLiveObservation(GuestLiveState.NoGame);
        }

        if (log.AppVersion is not { } version || log.PpuHashes.Count == 0 || log.BootRecordSha256 is not { } record)
        {
            return new GuestLiveObservation(GuestLiveState.GameStarting);
        }

        var boot = new GuestBootIdentity(emulator.ProcessId, emulator.StartedUtc, offset, record);
        if (_game?.Boot != boot)
        {
            var hash = log.PpuHashes[0].ToLowerInvariant();
            var (title, data, code, patches) = ReadBoot(path, offset, hash);
            _game = new GuestLiveGame(title ?? serial, new GuestGameKey(serial, version, hash), boot, path, data)
            {
                Code = code,
                PatchesApplied = patches
            };
        }

        if (_game.Data.Count == 0)
        {
            return new GuestLiveObservation(GuestLiveState.NoDataRange, _game);
        }

        var (enabled, port) = ReadIpc(emulator.Folder);
        var state = !enabled ? GuestLiveState.IpcDisabled
            : listening(port) ? GuestLiveState.Ready
            : GuestLiveState.IpcSilent;
        return new GuestLiveObservation(state, _game, port);
    }

    // The title is logged just before SYS: Serial. The segments of the main
    // executable are logged before its hash; later ones belong to system modules.
    private static (string? Title, GuestScanRange[] Data, GuestScanRange[] Code, int Patches) ReadBoot(string path, long offset, string ppuHash)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var start = Math.Max(0, offset - TitleBytes);
        stream.Position = start;
        var bytes = new byte[(int)Math.Min(stream.Length - start, MaxBootBytes)];
        var length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        var boot = (int)Math.Min(offset - start, length);
        var title = TitlePattern().Matches(Encoding.UTF8.GetString(bytes, 0, boot)).LastOrDefault()?.Groups["title"].Value.Trim();
        var text = Encoding.UTF8.GetString(bytes, boot, length - boot);
        var hash = text.IndexOf("PPU executable hash", StringComparison.Ordinal);
        var segments = hash < 0 ? string.Empty : text[..hash];
        var patches = AppliedPattern().Matches(text)
            .Count(match => match.Groups["hash"].Value.Equals("PPU-" + ppuHash, StringComparison.OrdinalIgnoreCase));
        return (string.IsNullOrEmpty(title) ? null : title, Ranges(segments, code: false), Ranges(segments, code: true), patches);
    }

    // Writable PT_LOAD segments are the game's own global data; memory the game
    // allocates later is named by GuestLogMemoryMap. Executable segments that
    // are not writable are its code, widened to whole 8-byte words.
    private static GuestScanRange[] Ranges(string text, bool code)
    {
        const uint executable = 1;
        const uint writable = 2;
        var found = new List<GuestScanRange>();
        foreach (Match match in SegmentPattern().Matches(text))
        {
            if (Hex(match, "vaddr") is not { } start || start == 0 || Hex(match, "memsz") is not { } size || size == 0 ||
                Hex(match, "flags") is not { } flags || (ulong)start + size > NclGuestImage.AddressSpaceEnd)
            {
                continue;
            }

            var words = (size + 7UL) & ~7UL;
            if (!code && (flags & writable) != 0)
            {
                found.Add(new GuestScanRange(start, size));
            }
            else if (code && (flags & (executable | writable)) == executable && start % 8 == 0 &&
                     (ulong)start + words <= NclGuestImage.AddressSpaceEnd)
            {
                found.Add(new GuestScanRange(start, (uint)words));
            }
        }

        var ranges = new List<GuestScanRange>();
        ulong end = 0;
        foreach (var range in found.OrderBy(range => range.Start))
        {
            if (range.Start >= end)
            {
                ranges.Add(range);
                end = range.End;
            }
        }

        return [.. ranges];
    }

    private static uint? Hex(Match match, string group) =>
        uint.TryParse(match.Groups[group].Value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    // RPCS3 writes this file when its IPC dialog is accepted. No file means the
    // defaults, and by default the server is off.
    private static (bool Enabled, int Port) ReadIpc(string folder)
    {
        var path = Path.Combine(folder, "config", "ipc.yml");
        if (!File.Exists(path) || new FileInfo(path).Length > MaxIpcBytes)
        {
            return (false, 0);
        }

        var text = File.ReadAllText(path);
        var enabled = IpcEnabledPattern().IsMatch(text);
        return int.TryParse(IpcPortPattern().Match(text).Groups["port"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) &&
               port is > 0 and <= 65535
            ? (enabled, port)
            : (false, 0);
    }

    [GeneratedRegex(@"\bSYS:\s*Title:\s*(?<title>[^\r\n]+)", RegexOptions.CultureInvariant)]
    private static partial Regex TitlePattern();

    [GeneratedRegex(
        @"\bppu_loader:\s*\*\*\s*Segment:\s*p_type=0x1,\s*p_vaddr=0x(?<vaddr>[0-9a-f]+),\s*p_filesz=0x[0-9a-f]+,\s*p_memsz=0x(?<memsz>[0-9a-f]+),\s*flags=0x(?<flags>[0-9a-f]+)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SegmentPattern();

    // bin_patch.cpp at 5a561078 reports each patch it applied with the hash it was applied to.
    [GeneratedRegex(@"\bPAT:\s*Applied patch \(hash='(?<hash>[^']+)'", RegexOptions.CultureInvariant)]
    private static partial Regex AppliedPattern();

    [GeneratedRegex(@"^IPC Server enabled:\s*true\s*$", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex IpcEnabledPattern();

    [GeneratedRegex(@"^IPC Port:\s*(?<port>[0-9]{1,5})\s*$", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex IpcPortPattern();
}
