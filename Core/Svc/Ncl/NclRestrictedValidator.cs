using R3Config.Mdl;

namespace R3Config.Svc;

// The restricted code-only rule (D2(b)) as a pure check over evidence runs.
// Not wired to production: NclStaticLowerer keeps refusing every Opcode B
// cheat (D2(a)). Conditions, from DECISIONS-CONSOLIDATED.md:
//  1 strictly EvidenceRequired, waiting only for the image (no hazard);
//  2 every run bound to the expected configuration with zero patches applied;
//  3-4 every op matches at least once and only inside the code segment;
//  5 no occurrence outside code at evidence time (a sample, not a proof);
//  6 the outcome does not depend on how boundary chunks are read;
//  7 every write applied, inside code, clear of other enabled patches;
//  8 the match count within the D4 limit or confirmed by the owner;
//  9 two distinct boots agree (D5(b)) and a later readback boot matches.
public static class NclRestrictedValidator
{
    public static NclRestrictedVerdict Evaluate(
        NclCheat cheat,
        NclFindReplaceQualification qualification,
        NclEvidenceConfiguration expected,
        IReadOnlyList<NclEvidenceRun> runs,
        NclReadbackRun? readback,
        IReadOnlyList<NclAddressRange> enabledPatchRanges,
        NclRestrictedPolicy policy,
        bool ownerConfirmedMatchCount = false)
    {
        ArgumentNullException.ThrowIfNull(cheat);
        ArgumentNullException.ThrowIfNull(qualification);
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(enabledPatchRanges);
        ArgumentNullException.ThrowIfNull(policy);

        if (qualification.Reasons.Contains(NclFindReplaceReason.LegacyRuntimeHazard))
        {
            return Reject(NclRestrictedReason.LegacyRuntimeHazard);
        }

        if (qualification.Status != NclFindReplaceStatus.EvidenceRequired ||
            !qualification.Reasons.SequenceEqual([NclFindReplaceReason.ImageUnavailable]))
        {
            return Reject(NclRestrictedReason.NotEvidenceRequired);
        }

        if (runs.Count < Math.Max(1, policy.RequiredRuns))
        {
            return Verdict(NclRestrictedStatus.EvidenceIncomplete, [NclRestrictedReason.TooFewRuns], [], 0, null);
        }

        var reasons = new List<NclRestrictedReason>();
        if (runs.Any(run => run.Configuration != expected))
        {
            reasons.Add(NclRestrictedReason.ConfigurationMismatch);
        }

        if (runs.Any(run => !run.ZeroPatchesApplied))
        {
            reasons.Add(NclRestrictedReason.PatchesApplied);
        }

        if (runs.Any(run => string.IsNullOrWhiteSpace(run.SessionMarker) ||
                            !IsSha256(run.CodeSha256) || !IsSha256(run.ModelAfterCodeSha256)))
        {
            reasons.Add(NclRestrictedReason.InvalidEvidence);
        }

        if (runs.Select(run => run.SessionMarker).Distinct(StringComparer.Ordinal).Count() != runs.Count)
        {
            reasons.Add(NclRestrictedReason.SameBootRepeated);
        }

        var first = runs[0];
        if (runs.Skip(1).Any(run => !Agree(first, run)))
        {
            reasons.Add(NclRestrictedReason.RunsDisagree);
        }

        var definitions = cheat.Operations.OfType<NclFindReplace>().ToArray();
        if (definitions.Length == 0 || definitions.Length != cheat.Operations.Count ||
            !first.Finds.Select(find => find.Line).SequenceEqual(definitions.Select(op => op.Line)))
        {
            return Reject(NclRestrictedReason.FindsMismatch);
        }

        var codeEnd = (ulong)first.CodeStart + first.CodeSize;
        if (first.CodeSize == 0 || codeEnd > NclGuestImage.AddressSpaceEnd ||
            enabledPatchRanges.Any(range => range.Start >= range.End))
        {
            return Reject(NclRestrictedReason.InvalidEvidence);
        }

        for (var index = 0; index < definitions.Length; index++)
        {
            CheckFind(first.Finds[index], definitions[index], first.CodeStart, codeEnd, enabledPatchRanges, reasons);
        }

        // The restricted contract admits only non-overlapping replacements.
        // The sequential Artemis reference still models overlapping operations.
        var writes = first.Finds.SelectMany(find => find.ModelWrites).ToArray();
        var sortedWrites = writes.OrderBy(write => write.Address).ToArray();
        for (var index = 1; index < sortedWrites.Length; index++)
        {
            var prior = sortedWrites[index - 1];
            if ((ulong)prior.Address + (ulong)prior.Bytes.Count > sortedWrites[index].Address)
            {
                reasons.Add(NclRestrictedReason.OverlappingModelWrites);
                break;
            }
        }

        if (reasons.Count > 0)
        {
            return Verdict(NclRestrictedStatus.Rejected, reasons, [], 0, null);
        }

        var matches = first.Finds.Sum(find => find.MatchesInCode.Count);
        if (matches > policy.MaxMatchesWithoutConfirmation && !ownerConfirmedMatchCount)
        {
            return Verdict(NclRestrictedStatus.OwnerConfirmationRequired, [NclRestrictedReason.MatchCountAboveLimit], writes, matches, null);
        }

        if (readback is null)
        {
            return Verdict(NclRestrictedStatus.ReadbackRequired, [NclRestrictedReason.ReadbackMissing], writes, matches, null);
        }

        if (readback.Configuration != expected)
        {
            reasons.Add(NclRestrictedReason.ConfigurationMismatch);
        }

        if (string.IsNullOrWhiteSpace(readback.SessionMarker))
        {
            reasons.Add(NclRestrictedReason.InvalidEvidence);
        }

        if (runs.Any(run => string.Equals(run.SessionMarker, readback.SessionMarker, StringComparison.Ordinal)))
        {
            reasons.Add(NclRestrictedReason.ReadbackFromEvidenceBoot);
        }

        if (!string.Equals(readback.CodeSha256, first.ModelAfterCodeSha256, StringComparison.OrdinalIgnoreCase))
        {
            reasons.Add(NclRestrictedReason.ReadbackMismatch);
        }

        return reasons.Count > 0
            ? Verdict(NclRestrictedStatus.Rejected, reasons, [], matches, null)
            : Verdict(NclRestrictedStatus.ConfirmedForTestedConfiguration, [], writes, matches, expected);
    }

    private static void CheckFind(
        NclEvidenceFind find,
        NclFindReplace definition,
        uint codeStart,
        ulong codeEnd,
        IReadOnlyList<NclAddressRange> enabledPatchRanges,
        List<NclRestrictedReason> reasons)
    {
        if (find.MatchesInCode.Count == 0)
        {
            reasons.Add(NclRestrictedReason.NoMatchInCode);
        }

        var patternLength = (ulong)definition.Original.Count;
        if (find.MatchesInCode.Any(address => address < codeStart || (ulong)address + patternLength > codeEnd))
        {
            reasons.Add(NclRestrictedReason.MatchOutsideCode);
        }

        if (find.OccurrencesOutsideCode != 0)
        {
            reasons.Add(NclRestrictedReason.OccurrenceOutsideCode);
        }

        if (!find.ChunkOutcomeInvariant)
        {
            reasons.Add(NclRestrictedReason.ChunkOutcomeDependsOnMapping);
        }

        var start = Math.Min(definition.Start, definition.Stop);
        var endExclusive = Math.Max(definition.Start, definition.Stop);
        var matchAddresses = find.MatchesInCode.ToHashSet();
        if (patternLength == 0 ||
            matchAddresses.Count != find.MatchesInCode.Count ||
            matchAddresses.Any(address => address < start || address >= endExclusive) ||
            (definition.MaxMatches != 0 && (ulong)find.ModelWrites.Count > definition.MaxMatches))
        {
            reasons.Add(NclRestrictedReason.FindsMismatch);
        }

        if (find.ModelWrites.Count == 0)
        {
            reasons.Add(NclRestrictedReason.MissingModelWrites);
        }

        foreach (var write in find.ModelWrites)
        {
            var end = (ulong)write.Address + (ulong)write.Bytes.Count;
            if (!write.Applied)
            {
                reasons.Add(NclRestrictedReason.WriteNotApplied);
            }

            if (write.Address < codeStart || end > codeEnd || write.Bytes.Count == 0)
            {
                reasons.Add(NclRestrictedReason.WriteOutsideCode);
            }

            if (!write.Bytes.SequenceEqual(definition.Replacement))
            {
                reasons.Add(NclRestrictedReason.ReplacementMismatch);
            }

            if (!matchAddresses.Contains(write.Address))
            {
                reasons.Add(NclRestrictedReason.FindsMismatch);
            }

            if (enabledPatchRanges.Any(range => write.Address < range.End && range.Start < end))
            {
                reasons.Add(NclRestrictedReason.OverlapsEnabledPatch);
            }
        }
    }

    private static bool Agree(NclEvidenceRun left, NclEvidenceRun right) =>
        left.CodeStart == right.CodeStart &&
        left.CodeSize == right.CodeSize &&
        string.Equals(left.CodeSha256, right.CodeSha256, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(left.ModelAfterCodeSha256, right.ModelAfterCodeSha256, StringComparison.OrdinalIgnoreCase) &&
        left.Finds.Count == right.Finds.Count &&
        left.Finds.Zip(right.Finds).All(pair =>
            pair.First.Line == pair.Second.Line &&
            pair.First.MatchesInCode.SequenceEqual(pair.Second.MatchesInCode) &&
            pair.First.OccurrencesOutsideCode == pair.Second.OccurrencesOutsideCode &&
            pair.First.ChunkOutcomeInvariant == pair.Second.ChunkOutcomeInvariant &&
            pair.First.ModelWrites.Count == pair.Second.ModelWrites.Count &&
            pair.First.ModelWrites.Zip(pair.Second.ModelWrites).All(write =>
                write.First.Address == write.Second.Address &&
                write.First.Applied == write.Second.Applied &&
                write.First.Bytes.SequenceEqual(write.Second.Bytes)));

    private static bool IsSha256(string value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static NclRestrictedVerdict Reject(NclRestrictedReason reason) =>
        Verdict(NclRestrictedStatus.Rejected, [reason], [], 0, null);

    private static NclRestrictedVerdict Verdict(
        NclRestrictedStatus status,
        IEnumerable<NclRestrictedReason> reasons,
        IReadOnlyList<NclGuestWrite> writes,
        int matches,
        NclEvidenceConfiguration? scope) =>
        new(status, reasons.Distinct().OrderBy(reason => reason).ToArray(), writes, matches, scope);
}
