using System.Buffers.Binary;

namespace R3Config.Svc.Discovery;

public enum PpuValueChange
{
    Unknown,
    Decrease,
    Increase
}

// The value that was found: its width and kind, and either its offset inside
// an object reached through a pointer or its fixed address. Observed is the
// direction the user's searches saw it move, or Unknown.
public sealed record PpuStoreTarget(int Width, bool FloatingPoint, int? Offset, uint? Address, PpuValueChange Observed = PpuValueChange.Unknown)
{
    public bool Valid => Width is 1 or 2 or 4 or 8 && (!FloatingPoint || Width is 4 or 8) &&
                         (Offset is { } offset ? Address is null && offset is >= short.MinValue and <= short.MaxValue : Address is not null);
}

public enum PpuStoreSource
{
    ReadModifyWrite,
    Arithmetic,
    Copy,
    CallResult,
    Unknown,
    Constant
}

public enum PpuCandidateReason
{
    SameSlotLoaded,
    ChangesDown,
    ChangesUp,
    ChangeSignUnknown,
    MatchesObserved,
    OpposesObserved,
    Clamped,
    Converted,
    StoresConstant,
    StoresSameValue,
    CopiesOtherValue,
    ComesFromCall,
    SourceNotFollowed,
    UpdatesBase,
    MayBeShared
}

// One store that writes the value's slot. ChangeAddress is the instruction
// that computed the stored value, LoadAddress the load of the old value.
public sealed record PpuStoreCandidate(
    uint Address,
    uint Word,
    PpuStoreSource Source,
    PpuValueChange Change,
    int Score,
    IReadOnlyList<PpuCandidateReason> Reasons,
    uint? ChangeAddress,
    uint? LoadAddress,
    bool UpdatesBase,
    PpuOperationKind ChangeKind = PpuOperationKind.Opaque,
    long ChangeImmediate = 0);

public enum PpuRankingVerdict
{
    NoCandidate,
    Tied,
    Leading
}

// Leading: one candidate scores at least LeadingScore and more than every
// other. LeadingScore needs a read-modify-write with a known change in the
// direction the user's own searches saw: on real games one offset is written by
// hundreds of unrelated stores, and the shape of the code alone named a wrong
// store there (reference run of 2026-12-18). Tied: the best ones are equal, or none is strong enough; the program
// then does not know and says so. Nothing here proves what an instruction
// does in the game: that needs the patch to be tried (R3-E).
public sealed record PpuStoreRanking(
    PpuRankingVerdict Verdict,
    IReadOnlyList<PpuStoreCandidate> Candidates,
    int Matched,
    long Examined,
    string CodeSha256);

// Static, read-only analysis of a code image: every store whose width and
// slot match the value, ranked by how its value was computed. Each store is
// followed backwards inside its own straight-line code only, at most Window
// instructions, and stops at anything it does not understand.
public static class PpuStoreAnalysis
{
    public const int Window = 32;
    public const int LeadingScore = 90;
    public const int MaxMatches = 65_536;
    private const int FollowSteps = 4;

    public static PpuStoreRanking Rank(PpuCodeImage image, PpuStoreTarget target, int keep = 20, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(target);
        if (!target.Valid || keep <= 0)
        {
            throw new ArgumentException("A store target needs a supported width and exactly one of an offset or an address.");
        }

        var found = new List<PpuStoreCandidate>();
        long examined = 0;
        foreach (var segment in image.Segments)
        {
            var code = new Code(segment);
            for (var index = 0; index < code.Count; index++)
            {
                if ((index & 0xFFFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                examined++;
                if (!IsStoreOpcode(code.Word(index)))
                {
                    continue;
                }

                var store = code.Op(index);
                if (store.Kind != PpuOperationKind.Store || !Matches(code, index, store, target))
                {
                    continue;
                }

                if (found.Count == MaxMatches)
                {
                    throw new MemoryScanLimitException("Too many stores write this slot to rank them.");
                }

                found.Add(Analyze(code, index, store, target));
            }
        }

        var ordered = found
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Source)
            .ThenBy(candidate => candidate.Address)
            .ToArray();
        var verdict = ordered.Length == 0 ? PpuRankingVerdict.NoCandidate
            : ordered[0].Score >= LeadingScore && (ordered.Length == 1 || ordered[1].Score < ordered[0].Score) ? PpuRankingVerdict.Leading
            : PpuRankingVerdict.Tied;
        return new PpuStoreRanking(verdict, ordered.Take(keep).ToArray(), ordered.Length, examined, image.Sha256);
    }

    // Loads of the value's slot whose result is compared and branched on in the
    // same straight-line code: where a game tests a flag or a threshold. A
    // control-flow cheat patches one of these branches instead of a store.
    public static IReadOnlyList<PpuBranchConsumer> Consumers(PpuCodeImage image, PpuStoreTarget target, int limit = 64, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(target);
        if (!target.Valid || target.FloatingPoint || limit <= 0)
        {
            return [];
        }

        var found = new List<PpuBranchConsumer>();
        foreach (var segment in image.Segments)
        {
            var code = new Code(segment);
            for (var index = 0; index < code.Count && found.Count < limit; index++)
            {
                if ((index & 0xFFFF) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var load = code.Op(index);
                if (load.Kind != PpuOperationKind.Load || load.Access.Update || !Matches(code, index, load, target))
                {
                    continue;
                }

                // load -> compare of that register -> conditional branch, at most 6 apart.
                var value = load.Destination;
                for (var at = index + 1; at < Math.Min(code.Count, index + 7); at++)
                {
                    var op = code.Op(at);
                    if (op.EndsBlock || op.Kind is PpuOperationKind.Opaque or PpuOperationKind.Call || op.Writes(value) && op.Kind != PpuOperationKind.Logical)
                    {
                        break;
                    }

                    var records = false;
                    if (op.Kind == PpuOperationKind.Logical && op.First == value)
                    {
                        // A mask (andi., rlwinm) of the flag word: follow the masked
                        // register. andi./andis. always set cr0; the others with Rc=1.
                        value = op.Destination;
                        records = (op.Word >> 26) is 28 or 29 || (op.Word & 1) != 0;
                        if (!records)
                        {
                            continue;
                        }
                    }

                    if (records || op.Kind == PpuOperationKind.Compare && (op.First == value || op.Second == value))
                    {
                        var branch = Enumerable.Range(at + 1, Math.Max(0, Math.Min(code.Count, at + 4) - at - 1))
                            .FirstOrDefault(i => code.Op(i).Kind == PpuOperationKind.ConditionalBranch, -1);
                        if (branch >= 0)
                        {
                            found.Add(new PpuBranchConsumer(code.Address(index), code.Address(at), code.Address(branch), code.Word(branch)));
                        }

                        break;
                    }
                }
            }
        }

        return found;
    }

    // D and DS form stores: stb(u), sth(u), stw(u), stfs(u), stfd(u), std(u);
    // and the X-form stores (opcode 31), decoded fully by PpuDecoder.
    private static bool IsStoreOpcode(uint word) => (word >> 26) is 31 or 36 or 37 or 38 or 39 or 44 or 45 or 52 or 53 or 54 or 55 or 62;

    private static bool Matches(Code code, int index, PpuOperation store, PpuStoreTarget target)
    {
        var access = store.Access;
        if (access.AccessWidth != target.Width || access.FloatingPoint != target.FloatingPoint)
        {
            return false;
        }

        if (access.IndexRegister >= 0)
        {
            return MatchesIndexed(code, index, access, target);
        }

        if (target.Offset is { } offset)
        {
            // r1 is the stack: a local copy, never the object.
            return access.Displacement == offset && access.BaseRegister is not (0 or 1);
        }

        if (access.BaseRegister == 0)
        {
            return unchecked((uint)access.Displacement) == target.Address;
        }

        return access.BaseRegister != 1 &&
               Constant(code, index, new PpuRegister(access.BaseRegister, false), 3) is { } basis &&
               unchecked((uint)(basis + access.Displacement)) == target.Address;
    }

    // EA = (rA|0) + rB. The slot is known only when register tracking gives one
    // of the two a constant: then that constant is the offset and the other the
    // object (or both are constants for a fixed address). Byte-reversed stores
    // keep a different byte order than the value the user searched, so they are
    // not matched. Unknown index registers are left for the run-time watch.
    private static bool MatchesIndexed(Code code, int index, PpuInstruction access, PpuStoreTarget target)
    {
        if (access.ByteReversed)
        {
            return false;
        }

        var rb = Constant(code, index, new PpuRegister(access.IndexRegister, false), 3);
        var ra = access.BaseRegister == 0 ? 0 : Constant(code, index, new PpuRegister(access.BaseRegister, false), 3);
        if (target.Offset is { } offset)
        {
            return rb == offset && access.BaseRegister is not (0 or 1) && ra is null ||
                   ra == offset && access.BaseRegister != 0 && access.IndexRegister != 1 && rb is null;
        }

        return ra is { } a && rb is { } b && unchecked((uint)(a + b)) == target.Address;
    }

    private static PpuStoreCandidate Analyze(Code code, int index, PpuOperation store, PpuStoreTarget target)
    {
        var reasons = new List<PpuCandidateReason>();
        var updates = store.Access.Update;
        if (updates)
        {
            reasons.Add(PpuCandidateReason.UpdatesBase);
        }

        var (def, at) = Follow(code, index, store.First, reasons);
        if (def is { Kind: PpuOperationKind.LoadImmediate } && Clamp(code, at, store.First, reasons) is { } clamped)
        {
            (def, at) = clamped;
        }

        var source = PpuStoreSource.Unknown;
        var change = PpuValueChange.Unknown;
        uint? load = null;
        var kind = def?.Kind ?? PpuOperationKind.Opaque;
        switch (kind)
        {
            case PpuOperationKind.Load:
                if (SameSlot(code, at, def!.Value, index, store))
                {
                    reasons.Add(PpuCandidateReason.StoresSameValue);
                    source = PpuStoreSource.Copy;
                }
                else
                {
                    reasons.Add(PpuCandidateReason.CopiesOtherValue);
                    source = PpuStoreSource.Copy;
                }

                break;
            case PpuOperationKind.LoadImmediate:
                reasons.Add(PpuCandidateReason.StoresConstant);
                source = PpuStoreSource.Constant;
                break;
            case PpuOperationKind.Call:
                reasons.Add(PpuCandidateReason.ComesFromCall);
                source = PpuStoreSource.CallResult;
                break;
            case PpuOperationKind.Opaque or PpuOperationKind.Other or PpuOperationKind.Compare or PpuOperationKind.Store or
                PpuOperationKind.NoRegister or PpuOperationKind.Branch or PpuOperationKind.ConditionalBranch or PpuOperationKind.Return:
                reasons.Add(PpuCandidateReason.SourceNotFollowed);
                break;
            default:
                (source, change, load) = Arithmetic(code, at, def!.Value, index, store, reasons);
                break;
        }

        var score = source switch
        {
            PpuStoreSource.ReadModifyWrite => 60,
            PpuStoreSource.Arithmetic => 30,
            PpuStoreSource.Copy => reasons.Contains(PpuCandidateReason.StoresSameValue) ? 4 : 15,
            PpuStoreSource.CallResult => 12,
            PpuStoreSource.Unknown => 10,
            _ => 5
        };
        if (change != PpuValueChange.Unknown)
        {
            score += source == PpuStoreSource.ReadModifyWrite ? 20 : 10;
        }

        if (target.Observed != PpuValueChange.Unknown && change != PpuValueChange.Unknown)
        {
            var same = target.Observed == change;
            reasons.Add(same ? PpuCandidateReason.MatchesObserved : PpuCandidateReason.OpposesObserved);
            score += same ? 15 : -25;
        }

        if (reasons.Contains(PpuCandidateReason.Clamped) && source is PpuStoreSource.ReadModifyWrite or PpuStoreSource.Arithmetic)
        {
            score += 5;
        }

        if (source == PpuStoreSource.ReadModifyWrite)
        {
            // A store through a register base can serve every object of a class.
            reasons.Add(PpuCandidateReason.MayBeShared);
        }

        return new PpuStoreCandidate(
            code.Address(index), code.Word(index), source, change, score, reasons.Distinct().ToArray(),
            def is { } computed && source is PpuStoreSource.ReadModifyWrite or PpuStoreSource.Arithmetic ? computed.Address : null,
            load, updates, kind, def?.Immediate ?? 0);
    }

    private static (PpuStoreSource Source, PpuValueChange Change, uint? Load) Arithmetic(
        Code code, int at, PpuOperation op, int storeIndex, PpuOperation store, List<PpuCandidateReason> reasons)
    {
        var slotOperand = 0;
        uint? load = null;
        foreach (var (operand, position) in new[] { (op.First, 1), (op.Second, 2) })
        {
            if (operand.IsNone)
            {
                continue;
            }

            var (def, defAt) = Follow(code, at, operand, null);
            if (def is { Kind: PpuOperationKind.Load } loaded && SameSlot(code, defAt, loaded, storeIndex, store))
            {
                slotOperand = position;
                load = loaded.Address;
                reasons.Add(PpuCandidateReason.SameSlotLoaded);
                break;
            }
        }

        var change = op.Kind switch
        {
            PpuOperationKind.AddImmediate => op.Immediate < 0 ? PpuValueChange.Decrease : op.Immediate > 0 ? PpuValueChange.Increase : PpuValueChange.Unknown,
            PpuOperationKind.Subtract or PpuOperationKind.FloatSubtract when slotOperand == 1 => PpuValueChange.Decrease,
            PpuOperationKind.Add when slotOperand != 0 => Sign(code, at, slotOperand == 1 ? op.Second : op.First),
            _ => PpuValueChange.Unknown
        };
        if (slotOperand == 0 && op.Kind != PpuOperationKind.AddImmediate)
        {
            // Without the old value, nothing says which operand is the value.
            change = PpuValueChange.Unknown;
        }

        reasons.Add(change switch
        {
            PpuValueChange.Decrease => PpuCandidateReason.ChangesDown,
            PpuValueChange.Increase => PpuCandidateReason.ChangesUp,
            _ => PpuCandidateReason.ChangeSignUnknown
        });
        return (slotOperand != 0 ? PpuStoreSource.ReadModifyWrite : PpuStoreSource.Arithmetic, change, load);
    }

    // The sign of an added register, when it is a constant.
    private static PpuValueChange Sign(Code code, int at, PpuRegister register) =>
        Constant(code, at, register, 3) is { } value
            ? value < 0 ? PpuValueChange.Decrease : value > 0 ? PpuValueChange.Increase : PpuValueChange.Unknown
            : PpuValueChange.Unknown;

    // value = limit when a condition held, else the computed value: follow the
    // other path once when a conditional branch jumps over the constant.
    private static (PpuOperation?, int)? Clamp(Code code, int at, PpuRegister register, List<PpuCandidateReason> reasons)
    {
        var branch = at >= 1 && code.Op(at - 1).Kind == PpuOperationKind.ConditionalBranch ? at - 1
            : at >= 2 && code.Op(at - 2).Kind == PpuOperationKind.ConditionalBranch ? at - 2
            : -1;
        if (branch < 0)
        {
            return null;
        }

        var earlier = Follow(code, branch, register, reasons);
        if (earlier.Def is not { } def || def.Kind is PpuOperationKind.Load or PpuOperationKind.LoadImmediate or PpuOperationKind.Call or
                PpuOperationKind.Opaque or PpuOperationKind.Other)
        {
            return null;
        }

        reasons.Add(PpuCandidateReason.Clamped);
        return earlier;
    }

    // The instruction that last wrote the register before index, through moves
    // and conversions.
    private static (PpuOperation? Def, int At) Follow(Code code, int index, PpuRegister register, List<PpuCandidateReason>? reasons)
    {
        var at = index;
        for (var step = 0; step < FollowSteps; step++)
        {
            var (def, defAt) = Definition(code, at, register);
            if (def is not { } found || found.Kind is not (PpuOperationKind.Move or PpuOperationKind.Convert))
            {
                return (def, defAt);
            }

            if (found.Kind == PpuOperationKind.Convert)
            {
                reasons?.Add(PpuCandidateReason.Converted);
            }

            register = found.First;
            at = defAt;
        }

        return (null, at);
    }

    private static (PpuOperation? Def, int At) Definition(Code code, int index, PpuRegister register)
    {
        var stop = Math.Max(0, index - Window);
        for (var at = index - 1; at >= stop; at--)
        {
            var op = code.Op(at);
            if (op.EndsBlock)
            {
                return (null, at);
            }

            if (op.Kind == PpuOperationKind.Call)
            {
                if (register.Volatile)
                {
                    return (op, at);
                }

                continue;
            }

            if (op.Writes(register))
            {
                return (op, at);
            }

            if (op.Kind == PpuOperationKind.Opaque)
            {
                return (null, at);
            }
        }

        return (null, stop);
    }

    // The load reads the slot the store writes: same base register, unchanged
    // in between, same displacement and width.
    private static bool SameSlot(Code code, int loadAt, PpuOperation load, int storeAt, PpuOperation store)
    {
        var l = load.Access;
        var s = store.Access;
        if (l.IndexRegister != s.IndexRegister || l.BaseRegister != s.BaseRegister || l.Displacement != s.Displacement ||
            l.AccessWidth != s.AccessWidth || l.ByteReversed != s.ByteReversed || l.Update || loadAt >= storeAt)
        {
            return false;
        }

        // An indexed pair reads the same slot only while both rA and rB hold.
        var basis = new PpuRegister(s.BaseRegister, false);
        var indexed = s.IndexRegister >= 0 ? new PpuRegister(s.IndexRegister, false) : PpuRegister.None;
        for (var at = loadAt + 1; at < storeAt; at++)
        {
            var op = code.Op(at);
            if (op.Writes(basis) || !indexed.IsNone && op.Writes(indexed) || op.Kind == PpuOperationKind.Opaque ||
                op.Kind == PpuOperationKind.Call && (basis.Volatile || indexed.Volatile))
            {
                return false;
            }
        }

        return true;
    }

    // A register's value when straight-line code sets it from constants.
    private static long? Constant(Code code, int index, PpuRegister register, int depth)
    {
        if (depth == 0 || register.FloatingPoint)
        {
            return null;
        }

        var (def, at) = Definition(code, index, register);
        if (def is not { } op)
        {
            return null;
        }

        return op.Kind switch
        {
            PpuOperationKind.LoadImmediate => op.Immediate,
            PpuOperationKind.AddImmediate => Constant(code, at, op.First, depth - 1) is { } basis ? (long)unchecked((int)(basis + op.Immediate)) : null,
            PpuOperationKind.Logical when op.HasImmediate && (op.Word >> 26) is 24 or 25 =>
                Constant(code, at, op.First, depth - 1) is { } basis ? (long)unchecked((int)((uint)basis | (uint)op.Immediate)) : null,
            _ => null
        };
    }

    // Words of one segment, decoded on demand.
    private sealed class Code(PpuCodeSegment segment)
    {
        private readonly ReadOnlyMemory<byte> _bytes = segment.Bytes;

        public int Count { get; } = segment.Bytes.Length / 4;

        public uint Address(int index) => segment.Start + (uint)index * 4;

        public uint Word(int index) => BinaryPrimitives.ReadUInt32BigEndian(_bytes.Span[(index * 4)..]);

        public PpuOperation Op(int index) => PpuDataFlow.Decode(Address(index), Word(index));
    }
}
