using System.Text;

namespace R3Config.Svc.Discovery;

// The memory map of one boot from its RPCS3 log. The first call reads the log
// from that boot on; later calls read only what was added. It never writes,
// connects to nothing and never moves on to another boot.
public sealed class GuestLogMemoryMap : IGuestMemoryMapSource
{
    private const long MaxLogBytes = 256L * 1024 * 1024;
    private const int WindowBytes = 1024 * 1024;
    private const int MarkBytes = 256;

    private readonly string _path;
    private readonly GuestBootIdentity _boot;
    private readonly GuestMemoryLog _log;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private byte[] _head = [];
    private byte[] _tail = [];
    private long _offset;
    private bool _ended;

    public GuestLogMemoryMap(
        string logPath, GuestBootIdentity boot, IReadOnlyList<GuestScanRange> staticRanges, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logPath);
        ArgumentNullException.ThrowIfNull(boot);
        ArgumentNullException.ThrowIfNull(staticRanges);
        _path = logPath;
        _boot = boot;
        _offset = boot.BootOffset;
        _log = new GuestMemoryLog(staticRanges);
        _clock = clock ?? TimeProvider.System;
    }

    // MapLost when the log cannot be read: what it said before no longer tells
    // which pages are still there.
    public Task<GuestMemoryMap> ReadAsync(CancellationToken cancellationToken) => Task.Run(
        () =>
        {
            lock (_gate)
            {
                try
                {
                    Update(cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw Lost("The RPCS3 log could not be read.", ex);
                }

                var now = _clock.GetUtcNow().UtcDateTime;
                return _ended
                    ? new GuestMemoryMap(GuestMapState.Ended, [], exact: false)
                    : _log.Build(_boot.ProcessStartedUtc, now);
            }
        },
        cancellationToken);

    private void Update(CancellationToken cancellationToken)
    {
        if (_ended)
        {
            return;
        }

        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = stream.Length;
        if (length > MaxLogBytes)
        {
            throw Lost("The RPCS3 log is larger than its limit.");
        }

        // The bytes already read must still be there, or it is another log.
        if (length < _offset || !Matches(stream, 0, _head) || !Matches(stream, _offset - _tail.Length, _tail))
        {
            _ended = true;
            return;
        }

        if (_head.Length == 0)
        {
            _head = Read(stream, 0, (int)Math.Min(MarkBytes, _offset));
        }

        while (_offset < length && !_ended)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var window = Read(stream, _offset, (int)Math.Min(WindowBytes, length - _offset));
            var consumed = window.AsSpan().LastIndexOf((byte)'\n') + 1;
            if (consumed == 0)
            {
                if (window.Length == WindowBytes)
                {
                    throw Lost("The RPCS3 log holds a line that is longer than its limit.");
                }

                // RPCS3 is still writing this line.
                return;
            }

            Feed(window.AsSpan(0, consumed));
            _offset += consumed;
            _tail = window[Math.Max(0, consumed - MarkBytes)..consumed];
        }
    }

    private void Feed(ReadOnlySpan<byte> lines)
    {
        var seen = _clock.GetUtcNow().UtcDateTime;
        for (var start = 0; start < lines.Length && !_ended;)
        {
            var line = lines[start..];
            line = line[..line.IndexOf((byte)'\n')];
            var offset = _offset + start;
            start += line.Length + 1;
            if (line.IndexOf("SYS: Serial:"u8) >= 0)
            {
                // The line that opened this boot, or another boot after it.
                _ended = offset != _boot.BootOffset;
            }
            else if (offset == _boot.BootOffset || line.IndexOf("Stopping emulator..."u8) >= 0)
            {
                _ended = true;
            }
            else if (GuestMemoryLog.MayMatter(line))
            {
                _log.Feed(Encoding.UTF8.GetString(line).TrimEnd('\r'), offset, seen);
            }
        }
    }

    private static bool Matches(FileStream stream, long position, byte[] expected) =>
        expected.Length == 0 || Read(stream, position, expected.Length).AsSpan().SequenceEqual(expected);

    private static byte[] Read(FileStream stream, long position, int length)
    {
        var bytes = new byte[length];
        stream.Position = position;
        var count = stream.ReadAtLeast(bytes, length, throwOnEndOfStream: false);
        return count == length ? bytes : bytes[..count];
    }

    private static GuestSnapshotException Lost(string message, Exception? inner = null) =>
        new(GuestSnapshotError.MapLost, message, inner);
}
