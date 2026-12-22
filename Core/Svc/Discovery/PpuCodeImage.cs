using System.Buffers.Binary;
using System.Security.Cryptography;

namespace R3Config.Svc.Discovery;

public sealed record PpuCodeSegment(uint Start, ReadOnlyMemory<byte> Bytes)
{
    public ulong End => (ulong)Start + (uint)Bytes.Length;
}

// The main executable's code as one boot holds it, complete and in memory
// only. Sha256 covers every segment in address order. PatchesApplied counts
// the patches RPCS3 reported applying to this executable at boot; with any of
// them the bytes are not the file's own and no patch is drafted from them.
public sealed class PpuCodeImage
{
    private readonly PpuCodeSegment[] _segments;

    public PpuCodeImage(GuestGameKey game, IReadOnlyList<PpuCodeSegment> segments, int patchesApplied = 0)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentOutOfRangeException.ThrowIfNegative(patchesApplied);
        _segments = [.. segments.OrderBy(segment => segment.Start)];
        ulong end = 0;
        foreach (var segment in _segments)
        {
            if (segment.Start % 4 != 0 || segment.Bytes.Length % 4 != 0 || segment.Bytes.IsEmpty ||
                segment.Start < end || segment.End > 1UL << 32)
            {
                throw new ArgumentException("Code segments are word-aligned, non-empty, ordered and do not overlap.");
            }

            end = segment.End;
        }

        if (_segments.Length == 0)
        {
            throw new ArgumentException("A code image needs at least one segment.");
        }

        Game = game;
        PatchesApplied = patchesApplied;
        Sha256 = Digest(_segments);
    }

    public GuestGameKey Game { get; }

    public int PatchesApplied { get; }

    public string Sha256 { get; }

    public IReadOnlyList<PpuCodeSegment> Segments => _segments;

    public long Length => _segments.Sum(segment => (long)segment.Bytes.Length);

    public bool TryWord(uint address, out uint word)
    {
        word = 0;
        if (address % 4 != 0)
        {
            return false;
        }

        foreach (var segment in _segments)
        {
            if (address >= segment.Start && (ulong)address + 4 <= segment.End)
            {
                word = BinaryPrimitives.ReadUInt32BigEndian(segment.Bytes.Span[(int)(address - segment.Start)..]);
                return true;
            }
        }

        return false;
    }

    public static string Digest(IEnumerable<PpuCodeSegment> segments)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var segment in segments)
        {
            hash.AppendData(segment.Bytes.Span);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

// Reads the code segments through the read-only snapshot session: in batches
// of the snapshot limit, every batch with the helper's own hash of the whole
// segment. The image is kept only when all batches are complete, belong to one
// boot, and their bytes give exactly the hash that every batch reported.
public static class PpuCodeReader
{
    public static async Task<PpuCodeImage> ReadAsync(
        GuestSnapshotSession session,
        IReadOnlyList<GuestScanRange> code,
        int patchesApplied,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(code);
        if (code.Count == 0)
        {
            throw new GuestSnapshotException(GuestSnapshotError.InvalidRequest, "The log names no code segment of this executable.");
        }

        var segments = new List<PpuCodeSegment>();
        GuestSessionMark? mark = null;
        foreach (var segment in code.OrderBy(range => range.Start))
        {
            var bytes = new byte[segment.Length];
            string? reported = null;
            for (var offset = 0L; offset < segment.Length; offset += GuestSnapshotRules.MaxBytes)
            {
                var part = new GuestScanRange(segment.Start + (uint)offset, (uint)Math.Min(GuestSnapshotRules.MaxBytes, segment.Length - offset));
                using var snapshot = await session.AcquireCodeAsync([part], segment, mark, cancellationToken).ConfigureAwait(false);
                if (mark is not null && snapshot.Mark != mark || snapshot.Unreadable.Count != 0 ||
                    snapshot.CodeSha256 is not { } hash || reported is not null && hash != reported ||
                    !snapshot.TryRead(part.Start, bytes.AsSpan((int)offset, (int)part.Length)))
                {
                    throw new GuestSnapshotException(GuestSnapshotError.Incomplete, "The code could not be read completely from one boot.");
                }

                mark = snapshot.Mark;
                reported = hash;
            }

            if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), reported, StringComparison.OrdinalIgnoreCase))
            {
                // The code changed between reads, or a read was wrong.
                throw new GuestSnapshotException(GuestSnapshotError.Incomplete, "The code read does not match the code hash of the same boot.");
            }

            segments.Add(new PpuCodeSegment(segment.Start, bytes));
        }

        return new PpuCodeImage(session.Request.Game, segments, patchesApplied);
    }
}
