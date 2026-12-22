namespace R3Config.Svc.Discovery;

// A load of the value that a branch depends on (see PpuStoreAnalysis.Consumers).
public sealed record PpuBranchConsumer(uint Load, uint Compare, uint Branch, uint BranchWord);

// What kind of cheat the evidence points to. Each kind needs its own patch
// shape. A store that was seen to only lower the value can be removed whatever
// it writes (a step, a cleared flag, cleared bits); the other kinds are named
// so that the user is told why no draft is offered, not given a wrong one.
public enum PpuCheatKind
{
    Unknown,
    // The value moves by steps (damage, spending, gains): neutralise or scale the step.
    ValueModification,
    // A fixed value is written over different old values (refill to 30).
    ConstantAssignment,
    // The fixed value is the largest one seen: a respawn or new-level refill.
    Reset,
    // The writer also writes other addresses: a patch would change those too.
    SharedStore,
    // Only 0 and 1 are written.
    FlagModification,
    // Bits are set or cleared in a word (unlocks, owned items, abilities).
    AbilityUnlock,
    // No writer can be patched; the game tests the value and branches: the
    // cheat changes the branch (consumers are listed).
    ControlFlowPatch
}

public sealed record PpuCheatClass(PpuCheatKind Kind, PpuWriterEvidence? Writer, IReadOnlyList<PpuBranchConsumer> Consumers)
{
    // PpuPatchDrafter has a patch for these; the rest are reported.
    public bool Draftable => Kind == PpuCheatKind.ValueModification ||
        (Kind is PpuCheatKind.FlagModification or PpuCheatKind.AbilityUnlock && Writer is { Effect: PpuWriteEffect.Decrease });
}

public static class PpuCheatClassifier
{
    // Classifies one writer by what it was seen to do at run time.
    public static PpuCheatKind Of(PpuWriterEvidence writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (writer.Shared)
        {
            return PpuCheatKind.SharedStore;
        }

        return writer.Shape switch
        {
            PpuWriteShape.Flag => PpuCheatKind.FlagModification,
            PpuWriteShape.BitsSet or PpuWriteShape.BitsCleared => PpuCheatKind.AbilityUnlock,
            PpuWriteShape.RaisedToConstant => PpuCheatKind.Reset,
            PpuWriteShape.Constant => PpuCheatKind.ConstantAssignment,
            _ => writer.Effect switch
            {
                PpuWriteEffect.Decrease or PpuWriteEffect.Increase => PpuCheatKind.ValueModification,
                PpuWriteEffect.SetConstant => PpuCheatKind.ConstantAssignment,
                _ => PpuCheatKind.Unknown
            }
        };
    }

    // The class of the whole finding: the decided writer when there is one,
    // else what the writers and the code say. A flag or bit word with no
    // usable writer but with branches on it is a control-flow patch.
    public static PpuCheatClass Classify(PpuWatchResult watch, PpuWriterDecision decision, IReadOnlyList<PpuBranchConsumer> consumers)
    {
        ArgumentNullException.ThrowIfNull(watch);
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(consumers);
        if (decision.Writer is { } writer)
        {
            return new(Of(writer), writer, consumers);
        }

        var kinds = watch.Writers.Select(Of).Distinct().ToArray();
        var flagLike = kinds.Length > 0 && kinds.All(kind => kind is PpuCheatKind.FlagModification or PpuCheatKind.AbilityUnlock);
        if ((kinds.Length == 0 || flagLike) && consumers.Count > 0)
        {
            return new(PpuCheatKind.ControlFlowPatch, null, consumers);
        }

        return new(kinds.Length == 1 ? kinds[0] : PpuCheatKind.Unknown, null, consumers);
    }
}
