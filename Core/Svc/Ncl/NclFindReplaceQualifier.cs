using R3Config.Mdl;

namespace R3Config.Svc;

// Offline qualification of a cheat that contains Opcode B. It never widens
// production eligibility: NclStaticLowerer still rejects every find/replace.
// ProvenStaticEquivalence means byte equivalence with the PRX semantics on
// the supplied image, under the load-time application that the existing
// static lowering already accepts; a post-apply readback stays required.
public static class NclFindReplaceQualifier
{
    public static NclFindReplaceQualification Qualify(
        NclCheat cheat,
        NclVerifyStat status,
        IReadOnlyList<string>? sourceLines = null,
        NclGuestImage? evidence = null,
        NclFindReplaceFidelity fidelity = NclFindReplaceFidelity.StrictPrx)
    {
        ArgumentNullException.ThrowIfNull(cheat);
        var reasons = new List<NclFindReplaceReason>();
        var defect = NclFindReplaceDefect.None;
        var needed = NclFindReplaceEvidence.None;
        var legacyHazard = false;

        // A malformed B line is kept by the parser as an unsupported op, so
        // parser rejection is decided before looking for find/replace ops.
        if (status == NclVerifyStat.Invalid || cheat.HasErr ||
            cheat.Operations.Any(op => op.Kind == NclOpKind.Unsupported))
        {
            return Result(NclFindReplaceStatus.Invalid, [NclFindReplaceReason.ParserInvalid], defect, needed, []);
        }

        var findReplace = cheat.Operations.OfType<NclFindReplace>().ToArray();
        if (findReplace.Length == 0)
        {
            throw new ArgumentException("The cheat contains no find/replace operation.", nameof(cheat));
        }

        var definitions = new List<NclFindReplaceDefinition>();
        foreach (var op in findReplace)
        {
            var decoded = NclFindReplaceReference.Decode(op);
            if (fidelity == NclFindReplaceFidelity.NormalizedText &&
                decoded.Defect == NclFindReplaceDefect.LineBufferOverflow)
            {
                // D7-L: the overflow is in the PRX buffer, not in the text.
                // Any later defect of the same line still decides strictly.
                decoded = NclFindReplaceReference.Decode(op.Raw, op.SecondRaw, enforceLineBuffer: false);
                legacyHazard |= decoded.IsOk;
            }

            if (decoded.IsOk)
            {
                definitions.Add(decoded.Definition!);
                continue;
            }

            if (defect == NclFindReplaceDefect.None)
            {
                defect = decoded.Defect;
            }

            reasons.Add(decoded.Defect is NclFindReplaceDefect.MissingSecondLine or
                NclFindReplaceDefect.LineShape or NclFindReplaceDefect.OddPatternLength
                ? NclFindReplaceReason.DefinitionInvalid
                : NclFindReplaceReason.DefinitionUndefined);
        }

        if (reasons.Contains(NclFindReplaceReason.DefinitionInvalid))
        {
            return Result(NclFindReplaceStatus.Invalid, Normalize(reasons), defect, needed, []);
        }

        var others = cheat.Operations.Where(op => op.Kind != NclOpKind.FindReplace).ToArray();
        if (reasons.Count == 0 && others.Length == 0 && definitions.All(HasNoEffect))
        {
            return Result(NclFindReplaceStatus.Unsupported, [NclFindReplaceReason.NoEffect], defect, needed, []);
        }

        if (cheat.ConstantWrite)
        {
            reasons.Add(NclFindReplaceReason.ConstantWrite);
        }

        foreach (var op in others)
        {
            switch (op)
            {
                case NclDirectWrite { Mode: NclWriteMode.Replace }:
                case NclTextWrite:
                case NclFloatWrite:
                    break;
                case NclCondensedWrite condensed when condensed.ValueIncrement == 0:
                    break;
                case NclCondensedWrite:
                    reasons.Add(NclFindReplaceReason.UnprovenStaticOperation);
                    break;
                default:
                    reasons.Add(NclFindReplaceReason.OtherRuntimeOperation);
                    break;
            }
        }

        if (reasons.Count == 0 && IsOrderDependent(others, definitions))
        {
            reasons.Add(NclFindReplaceReason.OrderDependentStaticWrite);
        }

        if (sourceLines is not null && !SourceMatches(findReplace, sourceLines))
        {
            reasons.Add(NclFindReplaceReason.SourceTextDivergence);
        }

        var blocking = Decide(reasons);
        if (blocking is not null)
        {
            return Result(blocking.Value, Normalize(reasons), defect, needed, []);
        }

        needed = NclFindReplaceEvidence.PostApplyReadback;
        if (legacyHazard)
        {
            // Never Proven: no evidence settles undefined legacy behaviour.
            reasons.Add(NclFindReplaceReason.LegacyRuntimeHazard);
            needed |= NclFindReplaceEvidence.LegacyRuntimeConfirmation;
        }

        if (status == NclVerifyStat.OptionSelectionRequired)
        {
            reasons.Add(NclFindReplaceReason.OptionSelectionPending);
            needed |= NclFindReplaceEvidence.OptionSelection;
        }

        if (sourceLines is null)
        {
            reasons.Add(NclFindReplaceReason.SourceTextUnverified);
            needed |= NclFindReplaceEvidence.SourceText;
        }

        if (evidence is null)
        {
            reasons.Add(NclFindReplaceReason.ImageUnavailable);
            needed |= NclFindReplaceEvidence.ExecutableImage | NclFindReplaceEvidence.SegmentClasses;
        }

        if (reasons.Count > 0)
        {
            return Result(NclFindReplaceStatus.EvidenceRequired, Normalize(reasons), defect, needed, []);
        }

        var working = evidence!.Clone();
        foreach (var definition in definitions)
        {
            reasons.AddRange(ProveOne(definition, evidence, working));
        }

        var writes = working.DiffFrom(evidence);
        if (writes.Count == 0 && reasons.Count == 0)
        {
            // Fail closed: a proof must change bytes; nothing to convert otherwise.
            reasons.Add(NclFindReplaceReason.NoMatch);
        }

        var outcome = Decide(reasons);
        if (outcome is not null)
        {
            return Result(outcome.Value, Normalize(reasons), defect, needed, []);
        }

        return Result(NclFindReplaceStatus.ProvenStaticEquivalence, [], defect, needed, writes);
    }

    // Window bytes that can decide a match: every start in [low, high) reads
    // cmpSize bytes, so [low, high + cmpSize - 1).
    public static (ulong Start, ulong End) ReadWindow(NclFindReplaceDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ulong low = Math.Min(definition.Start, definition.Stop);
        ulong high = Math.Max(definition.Start, definition.Stop);
        return high == low ? (low, low) : (low, high + (ulong)definition.Original.Count - 1);
    }

    private static IEnumerable<NclFindReplaceReason> ProveOne(
        NclFindReplaceDefinition definition,
        NclGuestImage evidence,
        NclGuestImage working)
    {
        if (HasNoEffect(definition))
        {
            NclFindReplaceReference.Run(definition, working);
            yield break;
        }

        var (start, end) = ReadWindow(definition);
        var content = evidence.Describe(start, end);
        if ((content & NclGuestImage.RangeContent.Mutable) != 0)
        {
            yield return NclFindReplaceReason.WindowReadsMutableMemory;
        }

        if ((content & (NclGuestImage.RangeContent.Volatile | NclGuestImage.RangeContent.Unmapped)) != 0)
        {
            yield return NclFindReplaceReason.WindowReadsVolatileMemory;
        }

        if (content != NclGuestImage.RangeContent.Immutable)
        {
            // The result already depends on runtime memory; no scan can prove it.
            if ((content & (NclGuestImage.RangeContent.Mutable | NclGuestImage.RangeContent.Volatile | NclGuestImage.RangeContent.Unmapped)) == 0)
            {
                yield return NclFindReplaceReason.WindowReadsVolatileMemory;
            }

            yield break;
        }

        // A chunk that reaches uncertain memory may be read or skipped at
        // activation: both outcomes must give the same trace.
        var skip = working.Clone();
        var read = working.Clone();
        var skipTrace = NclFindReplaceReference.Run(definition, skip, NclChunkReadPolicy.SkipUncertain);
        var readTrace = NclFindReplaceReference.Run(definition, read, NclChunkReadPolicy.ReadUncertain);
        var trace = NclFindReplaceReference.Run(definition, working);
        if (!SameEffect(skipTrace, readTrace) || !SameEffect(trace, skipTrace))
        {
            yield return NclFindReplaceReason.ChunkOutcomeDependsOnMapping;
        }

        if (trace.Writes.Count == 0)
        {
            yield return NclFindReplaceReason.NoMatch;
        }

        foreach (var write in trace.Writes)
        {
            var target = evidence.Describe(write.Address, (ulong)write.Address + (ulong)write.Bytes.Count);
            if (!write.Applied || target != NclGuestImage.RangeContent.Immutable)
            {
                yield return NclFindReplaceReason.WriteOutsideImmutableCode;
                break;
            }
        }
    }

    private static bool HasNoEffect(NclFindReplaceDefinition definition) =>
        definition.Start == definition.Stop ||
        // Reversed with a count: the counter starts at the larger address, so
        // only a start below the count leaves matches to take.
        (definition.Stop < definition.Start && definition.CountLimit > 0 &&
            definition.Start >= (uint)definition.CountLimit) ||
        definition.Original.SequenceEqual(definition.Replacement);

    private static bool SameEffect(NclFindReplaceTrace left, NclFindReplaceTrace right) =>
        left.Matches.SequenceEqual(right.Matches) &&
        left.Writes.Count == right.Writes.Count &&
        left.Writes.Zip(right.Writes).All(pair =>
            pair.First.Address == pair.Second.Address &&
            pair.First.Applied == pair.Second.Applied &&
            pair.First.Bytes.SequenceEqual(pair.Second.Bytes));

    // Another static write that lands in a B read window makes the result
    // depend on operation order and on how the two are lowered.
    private static bool IsOrderDependent(
        IReadOnlyList<NclOp> others,
        IReadOnlyList<NclFindReplaceDefinition> definitions)
    {
        foreach (var op in others)
        {
            if (!TryWriteRange(op, out var writeStart, out var writeEnd))
            {
                return true;
            }

            foreach (var definition in definitions)
            {
                var (start, end) = ReadWindow(definition);
                var reach = end + (ulong)definition.Replacement.Count;
                if (writeStart < reach && start < writeEnd)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryWriteRange(NclOp op, out ulong start, out ulong end)
    {
        start = 0;
        end = 0;
        try
        {
            switch (op)
            {
                case NclDirectWrite direct:
                    (start, end) = (direct.Address, checked(direct.Address + (ulong)direct.Value.Count));
                    return true;
                case NclTextWrite text:
                    (start, end) = (text.Address, checked(text.Address + (ulong)text.EncodedBytes.Count));
                    return true;
                case NclFloatWrite single:
                    (start, end) = (single.Address, checked(single.Address + (ulong)single.BigEndianBytes.Count));
                    return true;
                case NclCondensedWrite condensed when condensed.RepeatCount > 0:
                    start = condensed.Address;
                    end = checked(condensed.Address +
                        (condensed.AddressIncrement * (condensed.RepeatCount - 1)) +
                        (ulong)condensed.InitialValue.Count);
                    return true;
                default:
                    return false;
            }
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    // The PRX reads the two physical lines exactly as written: no extra
    // spaces, and the second line directly after the first.
    private static bool SourceMatches(IReadOnlyList<NclFindReplace> ops, IReadOnlyList<string> lines)
    {
        foreach (var op in ops)
        {
            var index = op.Line - 1;
            if (index < 0 || index + 1 >= lines.Count ||
                lines[index].TrimEnd('\r') != op.Raw ||
                lines[index + 1].TrimEnd('\r') != op.SecondRaw)
            {
                return false;
            }
        }

        return true;
    }

    private static NclFindReplaceStatus? Decide(IReadOnlyList<NclFindReplaceReason> reasons)
    {
        NclFindReplaceStatus? worst = null;
        foreach (var reason in reasons)
        {
            NclFindReplaceStatus? status = reason switch
            {
                NclFindReplaceReason.ParserInvalid or NclFindReplaceReason.DefinitionInvalid => NclFindReplaceStatus.Invalid,
                NclFindReplaceReason.NoEffect => NclFindReplaceStatus.Unsupported,
                NclFindReplaceReason.ConstantWrite or
                    NclFindReplaceReason.OtherRuntimeOperation or
                    NclFindReplaceReason.WindowReadsMutableMemory or
                    NclFindReplaceReason.WindowReadsVolatileMemory or
                    NclFindReplaceReason.WriteOutsideImmutableCode => NclFindReplaceStatus.RuntimeDependent,
                NclFindReplaceReason.DefinitionUndefined or
                    NclFindReplaceReason.UnprovenStaticOperation or
                    NclFindReplaceReason.OrderDependentStaticWrite or
                    NclFindReplaceReason.SourceTextDivergence or
                    NclFindReplaceReason.ChunkOutcomeDependsOnMapping or
                    NclFindReplaceReason.NoMatch => NclFindReplaceStatus.Ambiguous,
                _ => null
            };
            if (status is not null && (worst is null || status.Value < worst.Value))
            {
                worst = status;
            }
        }

        return worst;
    }

    private static NclFindReplaceReason[] Normalize(IEnumerable<NclFindReplaceReason> reasons) =>
        reasons.Distinct().OrderBy(reason => reason).ToArray();

    private static NclFindReplaceQualification Result(
        NclFindReplaceStatus status,
        IReadOnlyList<NclFindReplaceReason> reasons,
        NclFindReplaceDefect defect,
        NclFindReplaceEvidence needed,
        IReadOnlyList<NclGuestWrite> writes) =>
        new(status, reasons, defect, needed, writes);
}
