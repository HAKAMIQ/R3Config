using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace R3Config.Svc;

public enum NclLiveSessionState
{
    NoLog,
    Empty,
    // The log is older than the RPCS3 process that should be writing it.
    Stale,
    WaitingForGame,
    WrongGame,
    WrongVersion,
    AwaitingHash,
    Verified,
    Error,
    UnboundProcess
}

public sealed record NclLiveSessionSnapshot(
    NclLiveSessionState State,
    string? Serial,
    string? AppVersion,
    IReadOnlyList<string> PpuHashes,
    IReadOnlyList<string> SpuHashes,
    bool SessionStopped,
    long Offset,
    string? Error = null)
{
    // Unique within the observed log history, including repeated boots of one game.
    public Guid? SessionId { get; init; }

    // Byte offset of the SYS: Serial line that opened this boot. Unlike
    // SessionId it is reproducible: any reader of the same log content
    // computes the same value, so a later independent read can prove that the
    // boot it sees is the boot an earlier result was bound to.
    public long? BootOffset { get; init; }

    // SHA-256 of the log bytes before this boot (at most the first 512). The
    // bytes are final once the boot is logged, so this identifies the log
    // instance the boot belongs to, independently of when it was read.
    public string? BootPrefixSha256 { get; init; }

    // NclBootRecord of this boot up to its first PPU hash, or null before that
    // line is logged. It separates two emulator runs whose logs share the
    // banner and the boot offset, and matches the collector's origin.
    public string? BootRecordSha256 { get; init; }
}

// Reads the RPCS3.log of a game that may still be running. Only the part of
// the file written since the previous call is read, and only complete lines are
// consumed, so a record that RPCS3 is still writing is picked up on the next
// call. The reader only nominates identity and executable hashes; the PT_LOAD
// address evidence and run-key eligibility stay with
// NclPpuAddressDomainEvidenceCollector. It never writes anything.
public sealed class NclLiveSessionReader
{
    private const long MaxLogBytes = 256L * 1024 * 1024;
    private const int MaxReadBytes = 8 * 1024 * 1024;
    private const int HeadBytes = 512;
    private const int TailBytes = 256;
    private const string StopMarker = "Stopping emulator...";

    private static readonly Regex SerialPattern = new(
        @"\bSYS:\s*Serial:\s*(?<serial>[A-Z0-9]{9})\b",
        RegexOptions.Compiled |
        RegexOptions.CultureInvariant |
        RegexOptions.IgnoreCase |
        RegexOptions.NonBacktracking);

    private static readonly Regex VersionPattern = new(
        @"\bSYS:\s*Version:.*?\bAPP_VER=(?<version>[0-9][0-9.]*)",
        RegexOptions.Compiled |
        RegexOptions.CultureInvariant |
        RegexOptions.IgnoreCase);

    private static readonly Regex HashPattern = new(
        @"\b(?<kind>PPU|SPU) executable hash:\s*(?<prefix>PPU|SPU)-(?<hash>[0-9a-fA-F]{40})(?![0-9a-fA-F])",
        RegexOptions.Compiled |
        RegexOptions.CultureInvariant |
        RegexOptions.IgnoreCase);

    private readonly string _logPath;
    private readonly string _serial;
    private readonly string? _version;
    private readonly DateTime? _notBeforeUtc;

    private byte[] _head = [];
    private byte[] _tail = [];
    private long _offset;
    private string? _currentSerial;
    private string? _currentVersion;
    private bool _stopped;
    private Guid? _sessionId;
    private long? _bootOffset;
    private string? _bootPrefixSha256;
    private byte[] _bootRecord = [];
    private string? _bootRecordSha256;
    private readonly List<string> _ppu = [];
    private readonly List<string> _spu = [];

    public NclLiveSessionReader(
        string logPath,
        string serial,
        string? version,
        DateTime? notBeforeUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(serial);
        _logPath = logPath;
        _serial = serial.Trim().ToUpperInvariant();
        _version = PatVer.Norm(version);
        _notBeforeUtc = notBeforeUtc;
    }

    public string LogPath => _logPath;

    public NclLiveSessionSnapshot Update(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (!File.Exists(_logPath))
            {
                Reset();
                return Snapshot(NclLiveSessionState.NoLog);
            }

            using var stream = new FileStream(
                _logPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            if (length == 0)
            {
                Reset();
                return Snapshot(NclLiveSessionState.Empty);
            }

            if (length > MaxLogBytes)
            {
                return Snapshot(
                    NclLiveSessionState.Error,
                    "RPCS3.log is larger than the live evidence limit.");
            }

            if (_notBeforeUtc is { } notBefore &&
                File.GetLastWriteTimeUtc(_logPath) < notBefore.AddSeconds(-2))
            {
                Reset();
                return Snapshot(NclLiveSessionState.Stale);
            }

            // A replaced log (a new RPCS3 start truncates or recreates it) no
            // longer begins with the bytes this reader consumed from it.
            if (length < _offset || !ContentMatches(stream))
            {
                Reset();
            }

            ReadNewLines(stream, length, cancellationToken);
            CaptureBootPrefix(stream);
            return Evaluate();
        }
        catch (Exception ex) when (
            ex is IOException or
            UnauthorizedAccessException or
            ArgumentException or
            NotSupportedException)
        {
            return Snapshot(
                NclLiveSessionState.Error,
                ex.Message);
        }
    }

    // The first bytes and the last consumed bytes must still be what this
    // reader saw: a log rewritten to the same or a larger size is another file.
    private bool ContentMatches(FileStream stream)
    {
        return RangeMatches(stream, 0, _head) &&
               RangeMatches(stream, _offset - _tail.Length, _tail);
    }

    private static bool RangeMatches(
        FileStream stream,
        long position,
        byte[] expected)
    {
        if (expected.Length == 0)
        {
            return true;
        }

        var current = new byte[expected.Length];
        stream.Position = position;
        var read = stream.ReadAtLeast(
            current,
            current.Length,
            throwOnEndOfStream: false);
        return read == current.Length &&
               current.AsSpan().SequenceEqual(expected);
    }

    private void ReadNewLines(
        FileStream stream,
        long length,
        CancellationToken cancellationToken)
    {
        while (_offset < length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var want = (int)Math.Min(MaxReadBytes, length - _offset);
            var buffer = new byte[want];
            stream.Position = _offset;
            var read = stream.ReadAtLeast(
                buffer,
                want,
                throwOnEndOfStream: false);
            if (read <= 0)
            {
                return;
            }

            var lastNewLine = Array.LastIndexOf(buffer, (byte)'\n', read - 1);
            if (lastNewLine < 0)
            {
                // No complete line yet: either RPCS3 is mid-record, or the
                // line is longer than the window. Wait for more data.
                return;
            }

            var consumed = lastNewLine + 1;
            if (_offset == 0)
            {
                CaptureHead(stream, consumed);
            }

            // Lines are cut on the raw bytes so every line keeps its exact
            // file offset, whatever its encoding.
            var lineStart = 0;
            while (lineStart < consumed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var newLine = Array.IndexOf(buffer, (byte)'\n', lineStart, consumed - lineStart);
                var line = Encoding.UTF8.GetString(buffer, lineStart, newLine - lineStart);
                Feed(line.TrimEnd('\r'), _offset + lineStart);
                lineStart = newLine + 1;
            }

            _offset += consumed;
            CaptureTail(stream);
        }
    }

    private void CaptureTail(FileStream stream)
    {
        var size = (int)Math.Min(TailBytes, _offset);
        var tail = new byte[size];
        stream.Position = _offset - size;
        var read = stream.ReadAtLeast(
            tail,
            size,
            throwOnEndOfStream: false);
        _tail = read == size ? tail : [];
    }

    private void CaptureBootPrefix(FileStream stream)
    {
        if (_bootOffset is not { } boot || _bootPrefixSha256 is not null)
        {
            return;
        }

        var size = (int)Math.Min(HeadBytes, boot);
        var prefix = new byte[size];
        stream.Position = 0;
        var read = stream.ReadAtLeast(
            prefix,
            size,
            throwOnEndOfStream: false);
        if (read == size)
        {
            _bootPrefixSha256 = Convert.ToHexString(SHA256.HashData(prefix));
        }
    }

    private void CaptureHead(FileStream stream, int consumed)
    {
        var size = Math.Min(HeadBytes, consumed);
        if (size <= 0)
        {
            return;
        }

        var head = new byte[size];
        stream.Position = 0;
        var read = stream.ReadAtLeast(
            head,
            size,
            throwOnEndOfStream: false);
        if (read == size)
        {
            _head = head;
        }
    }

    private void Feed(string line, long lineOffset)
    {
        var serialMatch = SerialPattern.Match(line);
        if (serialMatch.Success)
        {
            // RPCS3 logs SYS: Serial at boot. A repeated serial begins a fresh
            // boot even if the previous stop was absent from the observed log.
            ResetSession();
            _sessionId = Guid.NewGuid();
            _bootOffset = lineOffset;
            _bootRecord = NclBootRecord.Extend([], line);
            _currentSerial = serialMatch.Groups["serial"].Value.ToUpperInvariant();
            return;
        }

        if (_currentSerial is null || _stopped)
        {
            return;
        }

        if (_bootRecordSha256 is null)
        {
            _bootRecord = NclBootRecord.Extend(_bootRecord, line);
        }

        if (line.Length == 0)
        {
            return;
        }

        if (line.Contains(StopMarker, StringComparison.OrdinalIgnoreCase))
        {
            _stopped = true;
            return;
        }

        var versionMatch = VersionPattern.Match(line);
        if (versionMatch.Success)
        {
            _currentVersion = versionMatch.Groups["version"].Value;
            return;
        }

        foreach (Match hashMatch in HashPattern.Matches(line))
        {
            var kind = hashMatch.Groups["kind"].Value.ToUpperInvariant();
            if (!kind.Equals(
                    hashMatch.Groups["prefix"].Value.ToUpperInvariant(),
                    StringComparison.Ordinal))
            {
                continue;
            }

            var hash = hashMatch.Groups["hash"].Value.ToLowerInvariant();
            var target = kind == "PPU" ? _ppu : _spu;
            if (!target.Contains(hash, StringComparer.Ordinal))
            {
                target.Add(hash);
            }

            if (kind == "PPU")
            {
                _bootRecordSha256 ??= Convert.ToHexString(_bootRecord);
            }
        }
    }

    private NclLiveSessionSnapshot Evaluate()
    {
        if (_currentSerial is null)
        {
            return Snapshot(NclLiveSessionState.WaitingForGame);
        }

        if (!_currentSerial.Equals(_serial, StringComparison.Ordinal))
        {
            return Snapshot(NclLiveSessionState.WrongGame);
        }

        // Both sides of the game identity need an application version.
        var detected = PatVer.Norm(_currentVersion);
        if (detected is null || _version is null)
        {
            return Snapshot(NclLiveSessionState.WaitingForGame);
        }

        if (!PatVer.Equals(detected, _version))
        {
            return Snapshot(NclLiveSessionState.WrongVersion);
        }

        return Snapshot(
            _ppu.Count == 0
                ? NclLiveSessionState.AwaitingHash
                : NclLiveSessionState.Verified);
    }

    private NclLiveSessionSnapshot Snapshot(
        NclLiveSessionState state,
        string? error = null) =>
        new(
            state,
            _currentSerial,
            _currentVersion,
            [.. _ppu],
            [.. _spu],
            _stopped,
            _offset,
            error)
        {
            SessionId = _sessionId,
            BootOffset = _bootOffset,
            BootPrefixSha256 = _bootPrefixSha256,
            BootRecordSha256 = _bootRecordSha256
        };

    private void ResetSession()
    {
        _currentSerial = null;
        _currentVersion = null;
        _stopped = false;
        _sessionId = null;
        _bootOffset = null;
        _bootPrefixSha256 = null;
        _bootRecord = [];
        _bootRecordSha256 = null;
        _ppu.Clear();
        _spu.Clear();
    }

    private void Reset()
    {
        ResetSession();
        _head = [];
        _tail = [];
        _offset = 0;
    }
}
