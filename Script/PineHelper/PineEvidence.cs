using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace R3Config.PineHelper;

// What the parent (R3Config) supplies on stdin. Identity comes from RPCS3.log
// (NclLiveSessionReader); the code segment from its "** Segment:" lines; the
// finds from NclFindReplaceReference.Decode. The helper reads nothing else.
public sealed record PineFindPlan(
    int Line,
    uint Start,
    uint Stop,
    int CountLimit,
    string Original,
    string Replacement);

public sealed record PinePlan(
    int Port,
    string Serial,
    string AppVersion,
    string PpuHash,
    uint CodeStart,
    uint CodeSize,
    IReadOnlyList<PineFindPlan> Finds);

public sealed record PineIdentity(
    string Serial,
    string AppVersion,
    string PpuHash,
    string Title,
    PineEmuStatus Status);

// End is exclusive and can be 2^32 for a range covering the last guest byte.
public sealed record PineRange(uint Start, ulong End);

public sealed record PineWriteEvidence(uint Address, bool Applied);

// No image bytes: match addresses, counts and hashes only. Original and
// replacement bytes are already public in the NCL text.
public sealed record PineFindEvidence(
    int Line,
    IReadOnlyList<uint> MatchesInCode,
    int OccurrencesOutsideCode,
    IReadOnlyList<PineRange> UnreadWindowRanges,
    IReadOnlyList<PineWriteEvidence> ModelWrites,
    bool ChunkOutcomeInvariant = false);

public sealed record PineEvidence(
    PineIdentity IdentityBefore,
    PineIdentity IdentityAfter,
    string Rpcs3Version,
    IReadOnlyList<PineRange> MappedPages,
    string CodeSha256,
    string ModelAfterCodeSha256,
    IReadOnlyList<PineFindEvidence> Finds,
    int Batches,
    int IdentityChecks);

public sealed class PinePlanException(string message) : Exception(message);

public sealed class PineIdentityException(string message) : Exception(message);

public sealed class PineLimitException(string message) : Exception(message);

public sealed class PineUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public sealed record PineLimits
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan BatchDeadline { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan SessionDeadline { get; init; } = TimeSpan.FromSeconds(120);
    public long MaxWindowBytes { get; init; } = (64L * 1024 * 1024) + 4096;
    public long MaxCodeBytes { get; init; } = 128L * 1024 * 1024;
    public int MaxBatches { get; init; } = 1024;
    public int MaxEvidenceBytes { get; init; } = 4 * 1024 * 1024;
    public int MaxReadsPerBatch { get; init; } = 56_249;
    public int MaxProbesPerBatch { get; init; } = 4096;
    public int BatchesPerIdentityCheck { get; init; } = 16;
    public int MaxFinds { get; init; } = 64;
    public int MaxMatchesAcrossFinds { get; init; } = 32_768;
}

[JsonSerializable(typeof(PinePlan))]
[JsonSerializable(typeof(PineEvidence))]
[JsonSourceGenerationOptions(WriteIndented = false, UseStringEnumConverter = true)]
internal sealed partial class PineJson : JsonSerializerContext;

public static partial class PinePlanValidator
{
    public const uint PageSize = 0x1000;

    public static void Validate(PinePlan plan, PineLimits limits)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ValidateLimits(limits);
        Require(plan.Port is > 0 and <= 65535, "Port must be 1..65535.");
        Require(plan.Serial is not null && SerialRx().IsMatch(plan.Serial), "Serial must be four letters and five digits.");
        Require(plan.AppVersion is not null && AppVersionRx().IsMatch(plan.AppVersion), "APP_VER must look like 01.00.");
        Require(plan.PpuHash is not null && PpuHashRx().IsMatch(plan.PpuHash), "The PPU hash must be PPU- and 40 hex digits.");
        Require(plan.CodeStart % PageSize == 0 && plan.CodeSize > 0 && plan.CodeSize % 8 == 0, "The code segment must start on a page and have a size in 8-byte words.");
        Require((ulong)plan.CodeStart + plan.CodeSize <= 0x1_0000_0000UL, "The code segment must fit in 32 bits.");
        if (plan.CodeSize > limits.MaxCodeBytes)
        {
            throw new PineLimitException($"Code segment of {plan.CodeSize} bytes exceeds {limits.MaxCodeBytes}.");
        }

        Require(plan.Finds is not null && plan.Finds.Count is > 0 && plan.Finds.Count <= limits.MaxFinds, "A plan needs 1..64 finds.");
        foreach (var find in plan.Finds!)
        {
            if (find is null)
            {
                throw new PinePlanException("A find entry is missing.");
            }

            Require(HexRx().IsMatch(find.Original ?? string.Empty) && HexRx().IsMatch(find.Replacement ?? string.Empty) &&
                    find.Original!.Length == find.Replacement!.Length && find.Original.Length is >= 8 and < 0x2000 &&
                    find.CountLimit >= 0 && find.Line > 0,
                "Each find needs upper-case hex patterns of equal length (4..4095 bytes), a count and a line.");
            var (start, end) = Window(find);
            if (end - start > (ulong)limits.MaxWindowBytes)
            {
                throw new PineLimitException($"Find window of {end - start} bytes exceeds {limits.MaxWindowBytes}.");
            }
        }
    }

    public static void ValidateLimits(PineLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        Require(limits.MaxReadsPerBatch is > 0 and <= 56_249 &&
                limits.MaxProbesPerBatch is > 0 and <= 4096 &&
                limits.BatchesPerIdentityCheck > 0 && limits.MaxBatches > 0 &&
                limits.MaxMatchesAcrossFinds is > 0 and <= 32_768,
            "PINE limits must preserve the request and evidence bounds.");
    }

    // [low, high + pattern - 1) as NclFindReplaceQualifier.ReadWindow.
    public static (ulong Start, ulong End) Window(PineFindPlan find)
    {
        ArgumentNullException.ThrowIfNull(find);
        ulong low = Math.Min(find.Start, find.Stop);
        ulong high = Math.Max(find.Start, find.Stop);
        var length = (ulong)(find.Original.Length / 2);
        return high == low ? (low, low) : (low, Math.Min(high + length - 1, 0x1_0000_0000UL));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new PinePlanException(message);
        }
    }

    [GeneratedRegex("^[A-Z]{4}[0-9]{5}$", RegexOptions.CultureInvariant)]
    private static partial Regex SerialRx();

    [GeneratedRegex("^[0-9]{2}\\.[0-9]{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex AppVersionRx();

    [GeneratedRegex("^PPU-[0-9a-f]{40}$", RegexOptions.CultureInvariant)]
    private static partial Regex PpuHashRx();

    [GeneratedRegex("^(?:[0-9A-F]{2})+$", RegexOptions.CultureInvariant)]
    private static partial Regex HexRx();
}
