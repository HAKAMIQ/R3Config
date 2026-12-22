namespace R3Config.Mdl;

// Evidence records for the restricted code-only rule (owner decision D2(b),
// not enabled: production stays D2(a)). One run is one boot of the tested
// configuration read through the PINE helper; nothing here holds image bytes.
public sealed record NclEvidenceConfiguration(
    string Serial,
    string AppVersion,
    string PpuHash,
    string Rpcs3Build,
    string SettingsSha256,
    string PatchSetSha256);

public sealed record NclEvidenceFind(
    int Line,
    IReadOnlyList<uint> MatchesInCode,
    int OccurrencesOutsideCode,
    bool ChunkOutcomeInvariant,
    IReadOnlyList<NclGuestWrite> ModelWrites);

public sealed record NclEvidenceRun(
    NclEvidenceConfiguration Configuration,
    string SessionMarker,
    bool ZeroPatchesApplied,
    uint CodeStart,
    uint CodeSize,
    string CodeSha256,
    string ModelAfterCodeSha256,
    IReadOnlyList<NclEvidenceFind> Finds);

// A later boot with the generated patch enabled; CodeSha256 of the code
// segment as read back.
public sealed record NclReadbackRun(
    NclEvidenceConfiguration Configuration,
    string SessionMarker,
    string CodeSha256);

public sealed record NclAddressRange(uint Start, uint End);

// D4 is experimental until real evidence exists: MaxMatchesWithoutConfirmation
// is a parameter, not a proven bound. D5(b) is RequiredRuns = 2.
public sealed record NclRestrictedPolicy(
    int MaxMatchesWithoutConfirmation = 8,
    int RequiredRuns = 2);

public enum NclRestrictedStatus
{
    Rejected,
    EvidenceIncomplete,
    OwnerConfirmationRequired,
    ReadbackRequired,
    ConfirmedForTestedConfiguration
}

public enum NclRestrictedReason
{
    NotEvidenceRequired,
    LegacyRuntimeHazard,
    ConfigurationMismatch,
    PatchesApplied,
    TooFewRuns,
    SameBootRepeated,
    RunsDisagree,
    FindsMismatch,
    NoMatchInCode,
    MatchOutsideCode,
    OccurrenceOutsideCode,
    ChunkOutcomeDependsOnMapping,
    WriteOutsideCode,
    WriteNotApplied,
    OverlapsEnabledPatch,
    MatchCountAboveLimit,
    ReadbackMissing,
    ReadbackFromEvidenceBoot,
    ReadbackMismatch,
    InvalidEvidence,
    MissingModelWrites,
    ReplacementMismatch,
    OverlappingModelWrites
}

// ConfirmedForTestedConfiguration is the strongest result and is limited to
// the configuration of the runs: same serial, APP_VER, PPU hash, RPCS3 build,
// settings and patch set. It is not Artemis equivalence and not a proof for
// any other configuration or activation time.
public sealed record NclRestrictedVerdict(
    NclRestrictedStatus Status,
    IReadOnlyList<NclRestrictedReason> Reasons,
    IReadOnlyList<NclGuestWrite> Writes,
    int MatchCount,
    NclEvidenceConfiguration? Scope);
