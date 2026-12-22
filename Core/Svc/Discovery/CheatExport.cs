using System.Globalization;
using System.Text.Json;
using R3Config.Mdl;

namespace R3Config.Svc.Discovery;

public enum CheatEvidenceStatus
{
    Candidate,
    Located,
    SessionBound,
    CrossSessionVerified,
    StaticPatchEligible,
    RuntimeExecutionRequired,
    Unsupported
}

public enum CheatOperation
{
    ValueCandidate,
    FixedAddressReplacement,
    PointerChain,
    Unsupported
}

// Where an observation came from. Only synthetic fixtures can be exported:
// field sessions through the snapshot bridge await the owner's validation, so
// Field observations stay evidence records and never produce NCL or YAML.
public enum CheatProvenance
{
    SyntheticFixture,
    Field
}

// Track 3 accepts synthetic observations. ExecutableSha256 identifies the
// byte image independently of the RPCS3 PPU hash used as a patch key.
public sealed record CheatGameIdentity(string Serial, string AppVersion, string PpuHash, string ExecutableSha256);

// SnapshotId names the two snapshots the bytes were read from; an observation
// without it is incomplete and proves nothing beyond its address.
public sealed record CheatObservation(
    CheatGameIdentity Game,
    string Session,
    uint Address,
    ReadOnlyMemory<byte> Before,
    ReadOnlyMemory<byte> After,
    NclAddressDomain? FileBackedDomain = null,
    CheatProvenance Provenance = CheatProvenance.SyntheticFixture,
    string SnapshotId = "")
{
    // Null unless both snapshots are of one boot, in order, and hold the whole
    // span. ExecutableSha256 is the code hash of the earlier one, read before
    // the observed change.
    public static CheatObservation? FromSnapshots(
        GuestSnapshot before, GuestSnapshot after, uint address, int length, NclAddressDomain? fileBackedDomain = null)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, 32);
        var original = new byte[length];
        var changed = new byte[length];
        if (before.Session != after.Session || before.Generation != after.Generation ||
            before.Sequence >= after.Sequence || before.CodeSha256 is null ||
            !before.TryRead(address, original) || !after.TryRead(address, changed))
        {
            return null;
        }

        var game = after.Game;
        return new CheatObservation(
            new CheatGameIdentity(game.Serial, game.AppVersion, game.PpuHash, before.CodeSha256),
            after.Session,
            address,
            original,
            changed,
            fileBackedDomain,
            after.Provenance,
            GuestSnapshotRules.Hash(before.Id, after.Id));
    }
}

public sealed record CheatDraft(
    string Name,
    string GameTitle,
    CheatOperation Operation,
    CheatGameIdentity? Game,
    uint? Address,
    ReadOnlyMemory<byte> Replacement,
    CheatObservation? First = null,
    CheatObservation? Second = null,
    CheatProvenance Provenance = CheatProvenance.SyntheticFixture);

// Binding is a SHA-256 over everything the preview claims: export contract,
// provenance, status, names, identity, address, replacement bytes and, for
// each observation, its session, snapshots, provenance, source and observed
// bytes and address domain. The evidence record and every exported text (NCL and YAML)
// carry it with the provenance, so a copied or detached output still names
// its origin and can be matched to its evidence (CheatExport.BelongsTo).
public sealed record CheatExportPreview(CheatEvidenceStatus Status, string Evidence, string? Ncl, string? RpcS3Yaml)
{
    public CheatProvenance Provenance { get; init; }

    // Synthetic-fixture exports are experimental, never verified real-game
    // cheats; nothing in Track 3 can produce a verified export today.
    public bool Experimental { get; init; } = true;

    public string Binding { get; init; } = string.Empty;
}

public static class CheatExport
{
    // Part of every binding: an export made under another conversion contract
    // never matches evidence of this one.
    public const string Contract = "R3-CHEAT-EXPORT-2";

    private const string Scope =
        "Synthetic fixture only; not verified on a real game or emulator session.";

    private const string FieldScope =
        "Field observation pending the owner's field validation; exports withheld.";

    private static readonly JsonSerializerOptions ReportOptions = new() { WriteIndented = true };

    // True only when the exported text carries this preview's binding and
    // provenance marker: an NCL or YAML copied from another preview, edited
    // to drop its marker, or produced elsewhere does not belong to it.
    public static bool BelongsTo(string exportedText, CheatExportPreview preview)
    {
        ArgumentNullException.ThrowIfNull(exportedText);
        ArgumentNullException.ThrowIfNull(preview);
        return preview.Binding.Length == 64 &&
               (string.Equals(exportedText, preview.Ncl, StringComparison.Ordinal) ||
                string.Equals(exportedText, preview.RpcS3Yaml, StringComparison.Ordinal)) &&
               exportedText.Contains(Marker(preview.Provenance, preview.Binding), StringComparison.Ordinal);
    }

    // True only when this preview is exactly what the given evidence produces
    // now. A preview kept after its draft, observations or snapshots changed
    // is stale and must not be exported.
    public static bool IsCurrent(CheatExportPreview preview, CheatDraft draft)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var current = Preview(draft);
        return preview.Binding.Length == 64 &&
               string.Equals(preview.Binding, current.Binding, StringComparison.Ordinal) &&
               preview.Status == current.Status &&
               string.Equals(preview.Evidence, current.Evidence, StringComparison.Ordinal) &&
               string.Equals(preview.Ncl, current.Ncl, StringComparison.Ordinal) &&
               string.Equals(preview.RpcS3Yaml, current.RpcS3Yaml, StringComparison.Ordinal);
    }

    public static CheatExportPreview Preview(CheatDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var bytes = draft.Replacement.Length <= 32 ? draft.Replacement.ToArray() : [];
        if (draft.Provenance != CheatProvenance.SyntheticFixture)
        {
            // No approved field snapshot and identity bridge: the observation
            // is recorded, its status never rises above a located candidate,
            // and no NCL or YAML is produced.
            return Report(draft, draft.Address is null ? CheatEvidenceStatus.Candidate : CheatEvidenceStatus.Located);
        }

        if (draft.Operation == CheatOperation.PointerChain)
        {
            return Report(draft, CheatEvidenceStatus.RuntimeExecutionRequired);
        }

        if (draft.Operation == CheatOperation.ValueCandidate)
        {
            return Report(draft, draft.Address is null ? CheatEvidenceStatus.Candidate : CheatEvidenceStatus.Located);
        }

        if (draft.Operation != CheatOperation.FixedAddressReplacement ||
            !ValidName(draft.Name) || !ValidName(draft.GameTitle) || bytes.Length == 0 ||
            draft.Address is null or 0 || (ulong)draft.Address.Value + (ulong)bytes.Length > (1UL << 32))
        {
            return Report(draft, CheatEvidenceStatus.Unsupported);
        }

        if (draft.Game is not { } game || !ValidIdentity(game) ||
            !Matches(draft.First, game, draft.Address.Value, bytes))
        {
            return Report(draft, CheatEvidenceStatus.Located);
        }

        var first = draft.First!;
        if (!Matches(draft.Second, game, draft.Address.Value, bytes) ||
            string.Equals(first.Session, draft.Second!.Session, StringComparison.Ordinal) ||
            string.Equals(first.SnapshotId, draft.Second.SnapshotId, StringComparison.Ordinal) ||
            !first.Before.Span.SequenceEqual(draft.Second.Before.Span))
        {
            return Report(draft, CheatEvidenceStatus.SessionBound);
        }

        var binding = Binding(draft, CheatEvidenceStatus.CrossSessionVerified);
        var ncl = $"{draft.Name}\n0\nR3Config offline fixture {Marker(draft.Provenance, binding)}\n0 {draft.Address.Value:X8} {Convert.ToHexString(bytes)}\n#\n";
        var document = NclParser.ReadText(ncl, dialect: NclDialect.ArtemisPs3);
        if (document.HasErr || document.Cheats.Count != 1)
        {
            return Report(draft, CheatEvidenceStatus.Unsupported);
        }

        var lowered = NclStaticLowerer.Lower(document.Cheats[0]);
        if (!lowered.IsOk || lowered.Writes.Count != 1 ||
            lowered.Writes[0].Address != draft.Address.Value || !lowered.Writes[0].Bytes.SequenceEqual(bytes))
        {
            return Report(draft, CheatEvidenceStatus.Unsupported);
        }

        var key = $"{game.Serial}-PPU-{game.PpuHash}";
        if (first.FileBackedDomain is not { } domain || draft.Second.FileBackedDomain != domain ||
            !string.Equals(key, domain.RunKey, StringComparison.OrdinalIgnoreCase))
        {
            return Report(draft, CheatEvidenceStatus.CrossSessionVerified, ncl);
        }

        var bound = NclAddressBinder.Bind(lowered, [domain]);
        var yaml = NclRpcS3Emitter.Emit(new NclRpcS3EmitRequest(
            bound, draft.Name, draft.GameTitle, game.Serial, game.AppVersion));
        if (!yaml.IsOk || string.IsNullOrEmpty(yaml.PatchText))
        {
            return Report(draft, CheatEvidenceStatus.CrossSessionVerified, ncl);
        }

        // The NCL above names the cross-session binding; the eligible preview
        // gets its own, carried by both texts.
        var eligible = Binding(draft, CheatEvidenceStatus.StaticPatchEligible);
        var eligibleNcl = ncl.Replace(Marker(draft.Provenance, binding), Marker(draft.Provenance, eligible), StringComparison.Ordinal);
        var header = $"# R3Config Cheat Discovery export. {Scope}\n# {Marker(draft.Provenance, eligible)}\n";
        return Report(draft, CheatEvidenceStatus.StaticPatchEligible, eligibleNcl, header + yaml.PatchText);
    }

    // Provenance and binding in one token that survives copying either text.
    private static string Marker(CheatProvenance provenance, string binding) =>
        $"provenance {provenance} binding {binding}";

    private static string Binding(CheatDraft draft, CheatEvidenceStatus status)
    {
        var game = draft.Game;
        return GuestSnapshotRules.Hash(
        [
            Contract,
            draft.Provenance.ToString(),
            status.ToString(),
            draft.Operation.ToString(),
            draft.Name,
            draft.GameTitle,
            game?.Serial ?? string.Empty,
            game?.AppVersion ?? string.Empty,
            game?.PpuHash ?? string.Empty,
            game?.ExecutableSha256 ?? string.Empty,
            draft.Address?.ToString("X8", CultureInfo.InvariantCulture) ?? string.Empty,
            Convert.ToHexString(draft.Replacement.Span),
            .. Parts(draft.First),
            .. Parts(draft.Second)
        ]);
    }

    // The same number of parts with and without an observation.
    private static string[] Parts(CheatObservation? observation) =>
    [
        observation is null ? "none" : "observed",
        observation?.Game.Serial ?? string.Empty,
        observation?.Game.AppVersion ?? string.Empty,
        observation?.Game.PpuHash ?? string.Empty,
        observation?.Game.ExecutableSha256 ?? string.Empty,
        observation?.Session ?? string.Empty,
        observation?.SnapshotId ?? string.Empty,
        observation?.Provenance.ToString() ?? string.Empty,
        observation?.Address.ToString("X8", CultureInfo.InvariantCulture) ?? string.Empty,
        observation is null ? string.Empty : Convert.ToHexString(observation.Before.Span),
        observation is null ? string.Empty : Convert.ToHexString(observation.After.Span),
        observation?.FileBackedDomain is { } domain
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{domain.RunKey}|{domain.GuestStart:X}|{domain.Length:X}|{domain.PatchAddressStart:X8}")
            : string.Empty
    ];

    private static bool Matches(CheatObservation? observation, CheatGameIdentity game, uint address, byte[] bytes) =>
        observation is not null &&
        observation.Provenance == CheatProvenance.SyntheticFixture &&
        observation.Game == game &&
        observation.Address == address &&
        !string.IsNullOrWhiteSpace(observation.Session) &&
        observation.Session.Length <= 128 &&
        observation.SnapshotId is { Length: 64 } && observation.SnapshotId.All(Uri.IsHexDigit) &&
        observation.Before.Length == bytes.Length &&
        !observation.Before.Span.SequenceEqual(bytes) &&
        observation.After.Span.SequenceEqual(bytes);

    private static bool ValidIdentity(CheatGameIdentity identity) =>
        identity.Serial is { Length: 9 } && identity.Serial.All(char.IsAsciiLetterOrDigit) &&
        identity.Serial.Equals(identity.Serial.ToUpperInvariant(), StringComparison.Ordinal) &&
        identity.AppVersion is { Length: 5 } version && version[2] == '.' &&
        char.IsAsciiDigit(version[0]) && char.IsAsciiDigit(version[1]) &&
        char.IsAsciiDigit(version[3]) && char.IsAsciiDigit(version[4]) &&
        identity.PpuHash is { Length: 40 } && identity.PpuHash.All(Uri.IsHexDigit) &&
        identity.ExecutableSha256 is { Length: 64 } && identity.ExecutableSha256.All(Uri.IsHexDigit);

    private static bool ValidName(string value) =>
        value is { Length: > 0 and <= 128 } &&
        !string.IsNullOrWhiteSpace(value) &&
        !value.Any(char.IsControl) && !value.StartsWith('#');

    private static CheatExportPreview Report(
        CheatDraft draft, CheatEvidenceStatus status, string? ncl = null, string? yaml = null)
    {
        var synthetic = draft.Provenance == CheatProvenance.SyntheticFixture;
        var binding = Binding(draft, status);
        var report = JsonSerializer.Serialize(new
        {
            Source = synthetic ? "Synthetic" : "Field",
            Provenance = draft.Provenance.ToString(),
            Experimental = true,
            Verification = synthetic ? Scope : FieldScope,
            Binding = binding,
            Status = status.ToString(),
            Operation = draft.Operation.ToString(),
            draft.Game,
            Address = draft.Address?.ToString("X8", CultureInfo.InvariantCulture),
            FirstSession = draft.First?.Session,
            SecondSession = draft.Second?.Session,
            FirstProvenance = draft.First?.Provenance.ToString(),
            SecondProvenance = draft.Second?.Provenance.ToString(),
            FirstSnapshot = draft.First?.SnapshotId,
            SecondSnapshot = draft.Second?.SnapshotId,
            SourceBytes = draft.First is { } observed ? Convert.ToHexString(observed.Before.Span) : null,
            ReplacementBytes = Convert.ToHexString(draft.Replacement.Span),
            AddressDomain = draft.First?.FileBackedDomain,
            Contract
        }, ReportOptions);
        return new CheatExportPreview(status, report, synthetic ? ncl : null, synthetic ? yaml : null)
        {
            Provenance = draft.Provenance,
            Experimental = true,
            Binding = binding
        };
    }
}
