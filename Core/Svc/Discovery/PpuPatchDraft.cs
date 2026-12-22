using System.Globalization;
using System.Text;
using R3Config.Mdl;

namespace R3Config.Svc.Discovery;

public enum PpuDraftIntent
{
    // Ammunition, ability, health, and money, points or experience that are spent.
    KeepFromDecreasing,

    // Money, points or experience that are gained by a constant.
    DoubleIncrease
}

public enum PpuDraftRefusal
{
    None,
    CodeAlreadyPatched,
    WordMismatch,
    NotDecreasing,
    UpdatesBase,
    NotConstantIncrease,
    IncreaseTooLarge,
    InvalidIdentity,
    ValidatorRejected,
    RoundTripFailed
}

public sealed record PpuPatchWord(uint Address, uint Original, uint Replacement);

// A patch that was built and checked, never tried. It names the executable by
// serial, APP_VER, PPU hash and the SHA-256 of the code it was built from, and
// keeps the original words so that it can be undone byte for byte. Nothing
// writes it to RPCS3: trying it is the separately authorized R3-E.
public sealed record PpuPatchDraft(
    string Name,
    string GameTitle,
    GuestGameKey Game,
    string CodeSha256,
    PpuDraftIntent Intent,
    IReadOnlyList<PpuPatchWord> Words,
    string Yaml,
    bool MayBeShared);

public sealed record PpuDraftResult(PpuPatchDraft? Draft, PpuDraftRefusal Refusal)
{
    public static PpuDraftResult Refused(PpuDraftRefusal refusal) => new(null, refusal);
}

public static class PpuPatchDrafter
{
    public const string Author = "R3Config Cheat Discovery (unverified draft)";

    // proven: what the watch saw this store do. It stands in for the code
    // analysis where that cannot tell the direction, for example a cleared flag.
    public static PpuDraftResult Draft(
        PpuCodeImage image, PpuStoreCandidate candidate, PpuDraftIntent intent, string name, string gameTitle, PpuWriterEvidence? proven = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(candidate);
        if (image.PatchesApplied > 0)
        {
            return PpuDraftResult.Refused(PpuDraftRefusal.CodeAlreadyPatched);
        }

        if (!ValidText(name) || !ValidText(gameTitle) || !ValidKey(image.Game))
        {
            return PpuDraftResult.Refused(PpuDraftRefusal.InvalidIdentity);
        }

        if (!image.TryWord(candidate.Address, out var stored) || stored != candidate.Word)
        {
            return PpuDraftResult.Refused(PpuDraftRefusal.WordMismatch);
        }

        PpuPatchWord word;
        if (intent == PpuDraftIntent.KeepFromDecreasing)
        {
            if (candidate.Change != PpuValueChange.Decrease ||
                (candidate.Source is not (PpuStoreSource.ReadModifyWrite or PpuStoreSource.Arithmetic) && !Lowers(proven, candidate)))
            {
                return PpuDraftResult.Refused(PpuDraftRefusal.NotDecreasing);
            }

            if (candidate.UpdatesBase)
            {
                // Removing it would also lose the new base address.
                return PpuDraftResult.Refused(PpuDraftRefusal.UpdatesBase);
            }

            word = new PpuPatchWord(candidate.Address, stored, PpuDataFlow.Nop);
        }
        else
        {
            if (candidate.Change != PpuValueChange.Increase || candidate.ChangeKind != PpuOperationKind.AddImmediate ||
                candidate.ChangeAddress is not { } at || !image.TryWord(at, out var add) || (add >> 26) is not (12 or 13 or 14))
            {
                return PpuDraftResult.Refused(PpuDraftRefusal.NotConstantIncrease);
            }

            var step = (long)unchecked((short)add);
            if (step <= 0 || step * 2 > short.MaxValue)
            {
                return PpuDraftResult.Refused(PpuDraftRefusal.IncreaseTooLarge);
            }

            word = new PpuPatchWord(at, add, (add & 0xFFFF_0000) | (uint)(step * 2));
        }

        PpuPatchWord[] words = [word];
        var yaml = Yaml(image, words, name, gameTitle);
        if (!Validates(yaml, image.Game))
        {
            return PpuDraftResult.Refused(PpuDraftRefusal.ValidatorRejected);
        }

        if (!RoundTrips(image, words))
        {
            return PpuDraftResult.Refused(PpuDraftRefusal.RoundTripFailed);
        }

        return new PpuDraftResult(
            new PpuPatchDraft(name, gameTitle, image.Game, image.Sha256, intent, words, yaml,
                candidate.Reasons.Contains(PpuCandidateReason.MayBeShared)),
            PpuDraftRefusal.None);
    }

    private static bool Lowers(PpuWriterEvidence? proven, PpuStoreCandidate candidate) =>
        proven is { Shared: false, Effect: PpuWriteEffect.Decrease, ConfirmedWrites: > 0, ContradictedWrites: 0 } &&
        proven.StoreAddress == candidate.Address && proven.Word == candidate.Word;

    // Applying the words changes the image; writing the originals back gives
    // exactly the image the draft was built from.
    public static bool RoundTrips(PpuCodeImage image, IReadOnlyList<PpuPatchWord> words)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(words);
        var copies = image.Segments.Select(segment => new PpuCodeSegment(segment.Start, segment.Bytes.ToArray())).ToArray();
        if (words.Count == 0 || !Write(copies, words, original: false) || PpuCodeImage.Digest(copies) == image.Sha256)
        {
            return false;
        }

        return Write(copies, words, original: true) && PpuCodeImage.Digest(copies) == image.Sha256;
    }

    // The draft passes the program's own patch-file reader and names exactly
    // this executable, serial and version.
    public static bool Validates(string yaml, GuestGameKey game)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        ArgumentNullException.ThrowIfNull(game);
        var read = new ReadSvc().ReadText(yaml, PatSrc.Unknown);
        return read.IsOk && read.Catalog.Entries.Count == 1 &&
               read.Catalog.Entries[0] is { } entry &&
               entry.Hash.Contains(game.PpuHash, StringComparison.OrdinalIgnoreCase) &&
               entry.Serials.Contains(game.Serial, StringComparer.OrdinalIgnoreCase) &&
               entry.GameVer.Contains(game.AppVersion, StringComparer.OrdinalIgnoreCase);
    }

    private static bool Write(PpuCodeSegment[] segments, IReadOnlyList<PpuPatchWord> words, bool original)
    {
        foreach (var word in words)
        {
            var segment = segments.FirstOrDefault(item => word.Address >= item.Start && (ulong)word.Address + 4 <= item.End);
            if (segment is null || word.Address % 4 != 0)
            {
                return false;
            }

            var span = System.Runtime.InteropServices.MemoryMarshal.AsMemory(segment.Bytes).Span[(int)(word.Address - segment.Start)..];
            var now = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(span);
            if (now != (original ? word.Replacement : word.Original))
            {
                return false;
            }

            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(span, original ? word.Original : word.Replacement);
        }

        return true;
    }

    private static string Yaml(PpuCodeImage image, IReadOnlyList<PpuPatchWord> words, string name, string title)
    {
        var game = image.Game;
        var originals = string.Join(", ", words.Select(word => string.Create(CultureInfo.InvariantCulture, $"0x{word.Address:X8}=0x{word.Original:X8}")));
        var text = new StringBuilder()
            .Append("Version: 1.2\n\n")
            .Append(CultureInfo.InvariantCulture, $"PPU-{game.PpuHash}:\n")
            .Append(CultureInfo.InvariantCulture, $"  {Quote(name)}:\n")
            .Append("    Games:\n")
            .Append(CultureInfo.InvariantCulture, $"      {Quote(title)}:\n")
            .Append(CultureInfo.InvariantCulture, $"        {game.Serial}: [ {game.AppVersion} ]\n")
            .Append(CultureInfo.InvariantCulture, $"    Author: {Quote(Author)}\n")
            .Append(CultureInfo.InvariantCulture, $"    Notes: {Quote($"Unverified draft, not tried in the game. Original words: {originals}. Code SHA-256 {image.Sha256}.")}\n")
            .Append("    Patch Version: 1.0\n")
            .Append("    Patch:\n");
        foreach (var word in words)
        {
            text.Append(CultureInfo.InvariantCulture, $"      - [ be32, 0x{word.Address:X8}, 0x{word.Replacement:X8} ]\n");
        }

        return text.ToString();
    }

    private static string Quote(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static bool ValidText(string value) =>
        value is { Length: > 0 and <= 128 } && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static bool ValidKey(GuestGameKey game) =>
        game.Serial is { Length: 9 } && game.Serial.All(char.IsAsciiLetterOrDigit) &&
        game.AppVersion is { Length: 5 } version && version[2] == '.' && version.Remove(2, 1).All(char.IsAsciiDigit) &&
        // The program's patch reader (ReadSvc) drops an all-zero hash as no executable.
        game.PpuHash is { Length: 40 } && game.PpuHash.All(char.IsAsciiHexDigit) && game.PpuHash.Any(digit => digit != '0');
}
