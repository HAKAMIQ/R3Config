namespace R3Config.Mdl;

// Artemis Opcode B (find/replace) exactly as the pinned Artemis PS3 PRX
// executes it: Dnawrkshp/ArtemisPS3 183ba3cb ArtemisPS3-PRX/main.c, ParseLine
// lines 495-577 (decode) and 704-755 (scan). The text reaches the PRX through
// ArtemisPS3-GUI/src/codes.c ShrinkCode without case normalisation.
// This is an offline reference model; it never touches a process.
public sealed record NclFindReplaceDefinition(
    uint Start,
    uint Stop,
    int CountLimit,
    IReadOnlyList<byte> Original,
    IReadOnlyList<byte> Replacement);

// Why a parsed B instruction has no proven PRX meaning. Every value except
// None leaves the PRX behaviour undefined or different from the parsed bytes.
public enum NclFindReplaceDefect
{
    None,
    MissingSecondLine,
    LineShape,
    LowercaseOpcode,
    CountTokenLength,
    AddressTokenLength,
    OddPatternLength,
    PatternTooShort,
    PatternTooLong,
    PatternLengthMismatch,
    LineBufferOverflow,
    CaseQuirkChangesBytes
}

public sealed record NclFindReplaceDecodeResult(
    NclFindReplaceDefect Defect,
    NclFindReplaceDefinition? Definition,
    string Detail)
{
    public bool IsOk => Defect == NclFindReplaceDefect.None && Definition is not null;
}

// Evidence class of a guest memory region. ImmutableCode: bytes that cannot
// change between load and activation (main executable R+X segment of a boot
// without applied patches). StableMutable: always mapped, content may change
// (main executable data). Volatile: mapping and content may both change.
public enum NclGuestRegionClass
{
    ImmutableCode,
    StableMutable,
    Volatile
}

public sealed record NclGuestRegion(
    uint Start,
    IReadOnlyList<byte> Bytes,
    NclGuestRegionClass Class);

// How a 0x1000-byte PRX chunk read behaves. Faithful: the read fails when any
// byte is unmapped. SkipUncertain: it also fails when any byte is Volatile.
// ReadUncertain: it never fails; unmapped bytes never compare equal.
public enum NclChunkReadPolicy
{
    Faithful,
    SkipUncertain,
    ReadUncertain
}

public sealed record NclFindReplaceMatch(
    uint Address,
    bool Written);

public sealed record NclGuestWrite(
    uint Address,
    IReadOnlyList<byte> Bytes,
    bool Applied);

public sealed record NclFindReplaceTrace(
    IReadOnlyList<NclFindReplaceMatch> Matches,
    IReadOnlyList<NclGuestWrite> Writes,
    int ChunksRead,
    int ChunksSkipped)
{
    // The bounded replay stopped at its match budget: the trace is partial
    // and must never be used as evidence.
    public bool BudgetExceeded { get; init; }
}

public enum NclFindReplaceStatus
{
    Invalid,
    Unsupported,
    RuntimeDependent,
    Ambiguous,
    EvidenceRequired,
    ProvenStaticEquivalence
}

[Flags]
public enum NclFindReplaceEvidence
{
    None = 0,
    ExecutableImage = 1,
    SegmentClasses = 2,
    SourceText = 4,
    OptionSelection = 8,
    PostApplyReadback = 16,

    // Undefined legacy PRX behaviour (lineBuf[100] overflow) cannot be settled
    // by any offline or PINE evidence; it keeps the cheat out of Proven.
    LegacyRuntimeConfirmation = 32
}

public enum NclFindReplaceReason
{
    ParserInvalid,
    DefinitionInvalid,
    DefinitionUndefined,
    NoEffect,
    ConstantWrite,
    OtherRuntimeOperation,
    UnprovenStaticOperation,
    OrderDependentStaticWrite,
    SourceTextDivergence,
    OptionSelectionPending,
    SourceTextUnverified,
    ImageUnavailable,
    WindowReadsMutableMemory,
    WindowReadsVolatileMemory,
    WriteOutsideImmutableCode,
    ChunkOutcomeDependsOnMapping,
    NoMatch,
    LegacyRuntimeHazard
}

// StrictPrx: only text whose pinned-PRX meaning is defined (the D6 model).
// NormalizedText (D7-L): a line that overflows the PRX lineBuf[100] keeps its
// textual meaning, with LegacyRuntimeHazard; every other defect stays strict.
public enum NclFindReplaceFidelity
{
    StrictPrx,
    NormalizedText
}

// StaticWrites is the byte difference a load-time patch must write; it is
// only filled for ProvenStaticEquivalence. Proof is relative to the supplied
// image: a post-apply readback is still required before any real use.
public sealed record NclFindReplaceQualification(
    NclFindReplaceStatus Status,
    IReadOnlyList<NclFindReplaceReason> Reasons,
    NclFindReplaceDefect Defect,
    NclFindReplaceEvidence EvidenceRequired,
    IReadOnlyList<NclGuestWrite> StaticWrites);
