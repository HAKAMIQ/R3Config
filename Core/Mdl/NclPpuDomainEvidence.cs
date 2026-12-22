namespace R3Config.Mdl;

public enum NclPpuDomainEvidenceCode
{
    Success,
    InvalidInput,
    InvalidRunKey,
    NotPpuRunKey,
    SerialScopeMismatch,
    LogTooLarge,
    ReadFailed,
    SessionNotFound,
    HashNotFound,
    InvalidSegment,
    NoLoadSegments,
    AmbiguousSegment
}

public sealed record NclPpuDomainEvidenceResult(
    bool IsOk,
    NclPpuDomainEvidenceCode Code,
    IReadOnlyList<NclAddressDomain> Domains,
    string? SourcePath,
    string? Error)
{
    // What this result was really read from; null only when nothing was read.
    public NclPpuEvidenceOrigin? Origin { get; init; }
}

// The log bytes and the boot that supplied address evidence, reported by the
// collector from its own read. A caller compares it with the boot or log it
// expected: checking the log before and after a read cannot exclude that the
// read itself saw something else.
// LogSha256: the complete log as read from a file; null for in-memory text.
// BootRecordSha256: NclBootRecord over the boot's lines, from SYS: Serial to
// the line that logs the target PPU hash; null when no such line was found.
public sealed record NclPpuEvidenceOrigin(
    string? LogSha256,
    string? BootRecordSha256);