using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using R3Config.Mdl;

namespace R3Config.Svc.Discovery;

// The running game as RPCS3 names it. PpuHash is 40 hex digits, no prefix.
public sealed record GuestGameKey(string Serial, string AppVersion, string PpuHash);

// One boot of one emulator process. Two boots of the same game differ here
// even though every value PINE reports is equal.
public sealed record GuestBootIdentity(
    int? ProcessId,
    DateTime ProcessStartedUtc,
    long BootOffset,
    string BootRecordSha256);

public sealed record GuestBootObservation(GuestGameKey Game, GuestBootIdentity Boot);

// What ties later reads to earlier ones once their bytes are gone.
public sealed record GuestSessionMark(int Generation, GuestBootIdentity Boot);

// Ranges are ascending and do not overlap. Code, when set, is hashed only:
// its bytes never enter a snapshot.
public sealed record GuestSnapshotRequest(
    GuestGameKey Game,
    IReadOnlyList<GuestScanRange> Ranges,
    GuestScanRange? Code = null);

public sealed record GuestSnapshotRegion(uint Start, ReadOnlyMemory<byte> Bytes);

// What a reader returns. Every requested byte is in Readable or Unreadable.
// Paused is true only when the emulator reported a pause at every check.
public sealed record GuestSnapshotData(
    GuestGameKey Game,
    string Title,
    string ServerVersion,
    bool Paused,
    IReadOnlyList<GuestSnapshotRegion> Readable,
    IReadOnlyList<GuestScanRange> Unreadable,
    string? CodeSha256,
    int Batches,
    int IdentityChecks)
{
    // Set when the reader gives the bytes away: the snapshot then uses them as
    // they are. Otherwise it makes its own copy.
    internal IDisposable? Memory { get; init; }
}

// PINE reads memory in batches, never atomically. Paused: the guest could not
// change between them. Running: the bytes can come from different frames, so
// related values must not be assumed to belong together.
public enum SnapshotConsistency
{
    Paused,
    Running
}

public enum GuestSnapshotError
{
    InvalidRequest,
    FieldNotAuthorized,
    NoRunningBoot,
    BootChanged,
    SessionChanged,
    IdentityMismatch,
    ProvenanceMismatch,
    Incomplete,
    ProtocolFailed,
    LimitExceeded,
    Unavailable,
    TimedOut,

    // The log that names the live memory can no longer be read.
    MapLost
}

public sealed class GuestSnapshotException(GuestSnapshotError error, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public GuestSnapshotError Error { get; } = error;
}

// One finished read-only acquisition, kept in memory only. Session names the
// boot and never the acquisition: two snapshots of one boot share it, so they
// can refine a trace and can never confirm each other as two sessions.
// Disposing gives the bytes back for the next snapshot; what it says about
// them stays.
public sealed class GuestSnapshot : IDisposable
{
    private readonly IDisposable? _memory;
    private GuestSnapshotRegion[]? _regions;

    internal GuestSnapshot(
        GuestBootObservation boot,
        GuestSnapshotData data,
        CheatProvenance provenance,
        int generation,
        int sequence)
    {
        Game = boot.Game;
        Boot = boot.Boot;
        Title = data.Title;
        Provenance = provenance;
        Generation = generation;
        Sequence = sequence;
        Consistency = data.Paused ? SnapshotConsistency.Paused : SnapshotConsistency.Running;
        Readable = data.Readable.Select(region => new GuestScanRange(region.Start, (uint)region.Bytes.Length)).ToArray();
        Unreadable = data.Unreadable.ToArray();
        CodeSha256 = data.CodeSha256;
        ContentSha256 = GuestSnapshotRules.Digest(data);
        Session = GuestSnapshotRules.Hash(
            provenance.ToString(),
            Game.Serial,
            Game.AppVersion,
            Game.PpuHash,
            Boot.ProcessId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            Boot.ProcessStartedUtc.Ticks.ToString(CultureInfo.InvariantCulture),
            Boot.BootOffset.ToString(CultureInfo.InvariantCulture),
            Boot.BootRecordSha256);
        Id = GuestSnapshotRules.Hash(
            Session,
            sequence.ToString(CultureInfo.InvariantCulture),
            ContentSha256,
            CodeSha256 ?? string.Empty);
        _memory = data.Memory;
        _regions =
        [
            .. data.Readable.OrderBy(region => region.Start)
                .Select(region => _memory is null ? region with { Bytes = region.Bytes.ToArray() } : region)
        ];
    }

    public GuestGameKey Game { get; }
    public GuestBootIdentity Boot { get; }
    public string Title { get; }
    public CheatProvenance Provenance { get; }
    public int Generation { get; }
    public GuestSessionMark Mark => new(Generation, Boot);
    public int Sequence { get; }
    public SnapshotConsistency Consistency { get; }
    public IReadOnlyList<GuestScanRange> Readable { get; }
    public IReadOnlyList<GuestScanRange> Unreadable { get; }
    public string? CodeSha256 { get; }
    public string ContentSha256 { get; }
    public string Session { get; }
    public string Id { get; }

    // False when any requested byte could not be read. The holes are listed in
    // Unreadable; reading one returns false, never zero bytes.
    public bool IsComplete => Unreadable.Count == 0;

    public long ReadableBytes => Readable.Sum(range => (long)range.Length);

    // A failed read can leave a partial destination.
    public bool TryRead(uint address, Span<byte> destination)
    {
        var regions = _regions;
        ObjectDisposedException.ThrowIf(regions is null, this);
        ulong cursor = address;
        var low = 0;
        var high = regions.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if ((ulong)regions[middle].Start + (ulong)regions[middle].Bytes.Length <= cursor)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        for (; low < regions.Length && !destination.IsEmpty && regions[low].Start <= cursor; low++)
        {
            var bytes = regions[low].Bytes.Span[(int)(cursor - regions[low].Start)..];
            var count = Math.Min(destination.Length, bytes.Length);
            bytes[..count].CopyTo(destination);
            destination = destination[count..];
            cursor += (uint)count;
        }

        return destination.IsEmpty;
    }

    public void Dispose()
    {
        _regions = null;
        _memory?.Dispose();
    }
}

public static class GuestSnapshotRules
{
    public const int MaxBytes = MemoryScanner.MaxScanBytes;
    public const int MaxRanges = MemoryScanner.MaxRanges;
    public const long MaxCodeBytes = 128L * 1024 * 1024;

    // A test server names itself with this suffix. Real emulator memory can
    // therefore never be recorded as a synthetic fixture.
    public const string SyntheticServerSuffix = "-fake";

    public static bool IsSyntheticServer(string? serverVersion) =>
        serverVersion is not null && serverVersion.EndsWith(SyntheticServerSuffix, StringComparison.Ordinal);

    public static void Validate(GuestSnapshotRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var game = request.Game;
        if (game is null ||
            game.Serial is not { Length: 9 } || !game.Serial.All(char.IsAsciiLetterOrDigit) ||
            game.AppVersion is not { Length: 5 } ||
            game.PpuHash is not { Length: 40 } || !game.PpuHash.All(char.IsAsciiHexDigitLower))
        {
            throw Invalid("A snapshot needs an exact serial, APP_VER and PPU hash.");
        }

        if (request.Ranges is not { Count: > 0 })
        {
            throw Invalid("A snapshot needs at least one guest range.");
        }

        if (request.Ranges.Count > MaxRanges)
        {
            throw Limit($"A snapshot covers at most {MaxRanges} ranges.");
        }

        ulong end = 0;
        ulong total = 0;
        foreach (var range in request.Ranges)
        {
            if (range.Length == 0 || range.End > NclGuestImage.AddressSpaceEnd || range.Start < end)
            {
                throw Invalid("Guest ranges must be ascending, separate and inside 32 bits.");
            }

            end = range.End;
            total += range.Length;
        }

        if (total > MaxBytes)
        {
            throw Limit($"A snapshot covers at most {MaxBytes} bytes.");
        }

        if (request.Code is not { } code)
        {
            return;
        }

        if (code.Length == 0 || code.Length % 8 != 0 || code.Start % 8 != 0 || code.End > NclGuestImage.AddressSpaceEnd)
        {
            throw Invalid("The code range must consist of whole 8-byte words.");
        }

        if (code.Length > MaxCodeBytes)
        {
            throw Limit($"The code range covers at most {MaxCodeBytes} bytes.");
        }
    }

    // The first ranges that fit into one snapshot.
    public static IReadOnlyList<GuestScanRange> Fit(IReadOnlyList<GuestScanRange> ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        var fit = new List<GuestScanRange>();
        uint left = MaxBytes;
        foreach (var range in ranges.Take(MaxRanges))
        {
            if (left == 0)
            {
                break;
            }

            fit.Add(range with { Length = Math.Min(range.Length, left) });
            left -= fit[^1].Length;
        }

        return fit;
    }

    // Every requested byte must be accounted for exactly once, in order. A
    // reader that lost a part cannot pass it off as a smaller snapshot.
    public static void CheckCoverage(GuestSnapshotRequest request, GuestSnapshotData data)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(data);
        var parts = data.Readable
            .Select(region => new GuestScanRange(region.Start, (uint)region.Bytes.Length))
            .Concat(data.Unreadable)
            .OrderBy(range => range.Start)
            .ToArray();
        var index = 0;
        foreach (var range in request.Ranges)
        {
            ulong cursor = range.Start;
            while (cursor < range.End)
            {
                if (index == parts.Length || parts[index].Length == 0 ||
                    parts[index].Start != cursor || parts[index].End > range.End)
                {
                    throw Incomplete("The snapshot does not cover every requested byte; nothing is kept.");
                }

                cursor = parts[index++].End;
            }
        }

        if (index != parts.Length || (request.Code is null) != (data.CodeSha256 is null))
        {
            throw Incomplete("The snapshot does not match its request; nothing is kept.");
        }
    }

    public static string Digest(GuestSnapshotData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var head = new byte[9];
        foreach (var region in data.Readable)
        {
            Head(1, region.Start, (uint)region.Bytes.Length);
            hash.AppendData(region.Bytes.Span);
        }

        foreach (var range in data.Unreadable)
        {
            Head(0, range.Start, range.Length);
        }

        return Convert.ToHexString(hash.GetHashAndReset());

        void Head(byte kind, uint start, uint length)
        {
            head[0] = kind;
            BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(1), start);
            BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(5), length);
            hash.AppendData(head);
        }
    }

    // SHA-256 over length-prefixed parts: no value can imitate a separator.
    internal static string Hash(params string[] parts)
    {
        var text = new StringBuilder();
        foreach (var part in parts)
        {
            text.Append(CultureInfo.InvariantCulture, $"{part.Length}:{part}\n");
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static GuestSnapshotException Invalid(string message) => new(GuestSnapshotError.InvalidRequest, message);

    private static GuestSnapshotException Limit(string message) => new(GuestSnapshotError.LimitExceeded, message);

    private static GuestSnapshotException Incomplete(string message) => new(GuestSnapshotError.Incomplete, message);
}
