using System.Buffers.Binary;

namespace R3Config.Svc.Discovery;

public enum MemoryValueType
{
    Unsigned8,
    Unsigned16,
    Unsigned32,
    Unsigned64,
    Signed8,
    Signed16,
    Signed32,
    Signed64,
    SinglePrecision,
    DoublePrecision,
    BytePattern
}

public enum MemoryScanKind
{
    Unknown,
    Exact,
    Changed,
    Unchanged,
    Increased,
    Decreased,
    GreaterThan,
    LessThan,
    Between
}

public readonly record struct GuestScanRange(uint Start, uint Length)
{
    public ulong End => (ulong)Start + Length;
}

// The provider fills the complete span and returns true. The caller keeps the
// snapshot immutable throughout a scan. The scanner never opens a connection.
public delegate bool GuestMemoryRead(uint address, Span<byte> destination);

public readonly record struct MemoryScanFormat(MemoryValueType Type, int PatternWidth = 0)
{
    public int Width => Type switch
    {
        MemoryValueType.Unsigned8 or MemoryValueType.Signed8 => 1,
        MemoryValueType.Unsigned16 or MemoryValueType.Signed16 => 2,
        MemoryValueType.Unsigned32 or MemoryValueType.Signed32 or MemoryValueType.SinglePrecision => 4,
        MemoryValueType.Unsigned64 or MemoryValueType.Signed64 or MemoryValueType.DoublePrecision => 8,
        MemoryValueType.BytePattern when PatternWidth is > 0 and <= 64 => PatternWidth,
        _ => throw new ArgumentOutOfRangeException(nameof(Type), "Unknown value type or invalid pattern width.")
    };

    // Numeric comparisons use IEEE ordering (NaN is unordered). Raw Changed
    // and Unchanged comparisons are byte-for-byte, including float payloads.
    internal int? Compare(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        return Type switch
        {
            MemoryValueType.Signed8 or MemoryValueType.Signed16 or MemoryValueType.Signed32 or MemoryValueType.Signed64 =>
                (left[0] ^ 0x80) != (right[0] ^ 0x80)
                    ? (left[0] ^ 0x80).CompareTo(right[0] ^ 0x80)
                    : left.SequenceCompareTo(right),
            MemoryValueType.SinglePrecision => CompareFloat(
                BinaryPrimitives.ReadSingleBigEndian(left), BinaryPrimitives.ReadSingleBigEndian(right)),
            MemoryValueType.DoublePrecision => CompareFloat(
                BinaryPrimitives.ReadDoubleBigEndian(left), BinaryPrimitives.ReadDoubleBigEndian(right)),
            _ => left.SequenceCompareTo(right)
        };
    }

    private static int? CompareFloat(double left, double right) =>
        double.IsNaN(left) || double.IsNaN(right) ? null : left.CompareTo(right);
}

public sealed record MemoryScanFilter(
    MemoryScanKind Kind,
    ReadOnlyMemory<byte> Value = default,
    ReadOnlyMemory<byte> Upper = default)
{
    internal bool Accepts(ReadOnlySpan<byte> value, ReadOnlySpan<byte> previous, MemoryScanFormat format) => Kind switch
    {
        MemoryScanKind.Unknown => true,
        MemoryScanKind.Exact => format.Compare(value, Value.Span) == 0,
        MemoryScanKind.Changed => !value.SequenceEqual(previous),
        MemoryScanKind.Unchanged => value.SequenceEqual(previous),
        MemoryScanKind.Increased => format.Compare(value, previous) is > 0,
        MemoryScanKind.Decreased => format.Compare(value, previous) is < 0,
        MemoryScanKind.GreaterThan => format.Compare(value, Value.Span) is > 0,
        MemoryScanKind.LessThan => format.Compare(value, Value.Span) is < 0,
        MemoryScanKind.Between => format.Compare(value, Value.Span) is >= 0 && format.Compare(value, Upper.Span) is <= 0,
        _ => throw new InvalidOperationException("Unexpected scan filter.")
    };
}

public sealed class MemoryScanResult
{
    internal MemoryScanResult(
        MemoryScanFormat format, IMemoryCandidates candidates, long examined, long unread, object? previousKey)
    {
        Format = format;
        Candidates = candidates;
        Examined = examined;
        Unread = unread;
        PreviousKey = previousKey;
    }

    public MemoryScanFormat Format { get; }
    public int Count => Candidates.Count;
    public long Examined { get; }
    public long Unread { get; }

    // What the candidates occupy in memory.
    public long Bytes => Candidates.Bytes;

    internal IMemoryCandidates Candidates { get; }

    // Names this result, and the one it was refined from, without keeping the
    // earlier one alive.
    internal object Key { get; } = new();
    internal object? PreviousKey { get; }

    public uint AddressAt(int index) => Candidates.AddressAt(index);

    public ReadOnlySpan<byte> ValueAt(int index) => Candidates.ValueAt(index);
}

public enum MemoryScanLimit
{
    Candidates,
    KeptBytes,
    FreeMemory
}

public sealed class MemoryScanLimitException(string message, MemoryScanLimit limit = MemoryScanLimit.Candidates) : Exception(message)
{
    public MemoryScanLimit Limit { get; } = limit;
}
