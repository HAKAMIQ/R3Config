namespace R3Config.Mdl;

// How the legacy Artemis PS3 GUI and PRX (Dnawrkshp/ArtemisPS3 183ba3cb)
// would treat one opcode-0 line that R3Config converts. These findings are
// diagnostics only: R3Config keeps its normalized textual reading and never
// copies the legacy behaviour into a patch.
public enum NclArtemisLegacyKind
{
    // The GUI (codes.c ShrinkCode / isCodeLineValid) deletes the line, for
    // example because of a trailing space or a trailing /* */ comment.
    LineDropped,

    // The line has 100 or more characters: the PRX copies it into its global
    // lineBuf[100] without a bound (main.c ConvertCodes). Undefined behaviour
    // in Artemis; the decoded bytes are still the textual ones.
    LineBufferOverflow,

    // Lower-case hex makes the PRX ReadHex decode different value bytes.
    ValueDiffers,

    // Lower-case hex makes the PRX ReadHex decode a different address.
    AddressDiffers,

    // The address token is not 8 digits: the PRX reads exactly 8 characters.
    AddressTokenLength,

    // The source line could not be matched to the parsed instruction (for
    // example after option substitution); compatibility is not determined.
    NotDetermined
}

public sealed record NclArtemisLegacyFinding(
    NclArtemisLegacyKind Kind,
    int Line,
    string R3Config,
    string LegacyArtemis);
