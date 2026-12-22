using System.Buffers.Binary;

namespace R3Config.Svc.Discovery;

// What one store did to the watched value while it was armed.
public enum PpuWriteEffect
{
    None,
    Decrease,
    Increase,
    SetConstant,
    Unchanged,
    Mixed
}

public enum PpuWriteVerdict
{
    NoWriterSeen,
    OneWriter,
    SeveralWriters
}

// A stop at an armed store, as the emulator reported it before the store ran:
// the word at the program counter, the 32 general and 32 floating-point
// registers (raw bits) and the bytes at the effective address (old value).
// TargetBytes: the watched value at this stop (any store), so that a change no
// armed store explains is seen.
public readonly record struct PpuWriteStop(uint ProgramCounter, uint Word, ulong[] Gprs, ulong[] Fprs, byte[]? OldBytes, byte[]? TargetBytes = null);

// Changes of the watched value between stops that no armed store made: the
// writer of those is outside the candidate set (or another thread's).
public sealed record PpuUnexplainedChanges(int Down, int Up, int Other)
{
    public int Total => Down + Up + Other;
}

public sealed record PpuWatchLimits(int MismatchesBeforeDisarm = 8, int MaxStopsPerStore = 64, int MaxStops = 4096, int MaxOtherAddresses = 16)
{
    public bool Valid => MismatchesBeforeDisarm > 0 && MaxStopsPerStore >= MismatchesBeforeDisarm && MaxStops > 0 && MaxOtherAddresses >= 0;
}

// One armed store and the stops it produced. Shared: it also wrote other
// addresses, so a patch on it would change those values too.
public sealed record PpuWriterEvidence(
    uint StoreAddress,
    uint Word,
    int TargetHits,
    int OtherHits,
    IReadOnlyList<uint> OtherAddresses,
    PpuWriteEffect Effect,
    ulong? ConstantValue,
    bool Disarmed,
    int ConfirmedWrites = 0,
    int ContradictedWrites = 0,
    PpuWriteShape Shape = PpuWriteShape.Unknown)
{
    public bool Shared => OtherHits > 0;
}

// How the written values relate to the old ones (memory form, store width).
public enum PpuWriteShape
{
    Unknown,
    // Old to new by a fixed step, or by varying amounts.
    Step,
    // Only 0 and 1 were seen.
    Flag,
    // New = old with bits set (or cleared) and nothing else changed.
    BitsSet,
    BitsCleared,
    // The same value over different olds, and it was the largest seen.
    RaisedToConstant,
    Constant
}

public sealed record PpuWatchResult(
    PpuWriteVerdict Verdict,
    IReadOnlyList<PpuWriterEvidence> Writers,
    IReadOnlyList<PpuWriterEvidence> Others,
    int Stops,
    PpuUnexplainedChanges? Unexplained = null);

public sealed class PpuWatchIdentityException(string message) : Exception(message);

public enum PpuWriterRefusal
{
    None,
    DirectionUnknown,
    NoWriterSeen,
    NoWriterInDirection,
    SeveralWritersInDirection,
    SharedStore,
    TooFewWrites,
    // The single-stepped store did not leave the value its registers predicted.
    WriteContradicted,
    // No write of the writer was seen landing in memory.
    WriteNotConfirmed,
    // The value also moved that way while no armed store ran: another writer
    // exists outside the candidates, so a patch on this one would not hold it.
    UnwatchedWriter
}

// Whether the watch is strong enough for an R3-D draft. Reaching the writer is
// not proof that a patch on it is safe (R3-E tries it); this only refuses the
// cases the evidence already shows to be unsafe or unclear.
public sealed record PpuWriterDecision(PpuWriterRefusal Refusal, PpuWriterEvidence? Writer, IReadOnlyList<PpuWriterEvidence> Resets)
{
    public bool DraftAllowed => Refusal == PpuWriterRefusal.None;

    public const int MinimumWrites = 2;

    // Observed: the direction the user's own searches saw. A draft needs exactly
    // one writer that moved the value that way, at least twice, at this address
    // only. Stores that set a constant (respawn, new level) are reported as
    // resets, not drafted.
    // requireConfirmed: the writer must also have been seen writing what its
    // registers said (single step or the next stop's old value). The program
    // asks for it; the synthetic model tests may not.
    public static PpuWriterDecision Decide(PpuWatchResult watch, PpuValueChange observed, bool requireConfirmed = false)
    {
        ArgumentNullException.ThrowIfNull(watch);
        var resets = watch.Writers.Where(w => w.Effect == PpuWriteEffect.SetConstant).ToArray();
        if (observed == PpuValueChange.Unknown)
        {
            return new(PpuWriterRefusal.DirectionUnknown, null, resets);
        }

        if (watch.Writers.Count == 0)
        {
            return new(PpuWriterRefusal.NoWriterSeen, null, resets);
        }

        var effect = observed == PpuValueChange.Decrease ? PpuWriteEffect.Decrease : PpuWriteEffect.Increase;
        var matching = watch.Writers.Where(w => w.Effect == effect).ToArray();
        var unwatched = watch.Unexplained is { } u && (observed == PpuValueChange.Decrease ? u.Down : u.Up) > 0;
        return matching switch
        {
            [] => new(PpuWriterRefusal.NoWriterInDirection, null, resets),
            [_, _, ..] => new(PpuWriterRefusal.SeveralWritersInDirection, null, resets),
            [{ Shared: true } shared] => new(PpuWriterRefusal.SharedStore, shared, resets),
            [{ TargetHits: < MinimumWrites } few] => new(PpuWriterRefusal.TooFewWrites, few, resets),
            [{ ContradictedWrites: > 0 } wrong] => new(PpuWriterRefusal.WriteContradicted, wrong, resets),
            [{ ConfirmedWrites: 0 } unseen] when requireConfirmed => new(PpuWriterRefusal.WriteNotConfirmed, unseen, resets),
            [var other] when unwatched => new(PpuWriterRefusal.UnwatchedWriter, other, resets),
            [var writer] => new(PpuWriterRefusal.None, writer, resets)
        };
    }
}

// Runtime confirmation of R3-C: each candidate store is armed with an
// execution breakpoint in the PPU interpreter (RPCS3 GDB stub, Z0). At a stop
// the store has not run yet, so its effective address and the value it will
// write come from the registers exactly (Power ISA Book I 3.3). The watch
// decides which stores to disarm and what each one did; it never writes guest
// memory and is not given the answer: only the value's address and width.
public sealed class PpuWriteWatch
{
    private readonly uint _target;
    private readonly int _width;
    private readonly PpuWatchLimits _limits;
    private readonly Dictionary<uint, Slot> _slots = [];
    private int _stops;
    // The value the watched address should hold now (memory form), as far as
    // the armed stores explain it; null until the first read.
    private ulong? _expected;
    private (Slot Slot, ulong Value)? _last;
    private int _unexplainedDown;
    private int _unexplainedUp;
    private int _unexplainedOther;

    public PpuWriteWatch(IEnumerable<(uint Address, uint Word)> candidates, uint target, int width, PpuWatchLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        _limits = limits ?? new PpuWatchLimits();
        if (width is not (1 or 2 or 4 or 8) || !_limits.Valid)
        {
            throw new ArgumentException("A watch needs a width of 1, 2, 4 or 8 bytes and valid limits.");
        }

        _target = target;
        _width = width;
        foreach (var (address, word) in candidates)
        {
            var op = PpuDecoder.Decode(address, Bytes(word));
            if (op.Kind != PpuInstructionKind.Store || op.AccessWidth != width || address % 4 != 0)
            {
                throw new ArgumentException($"0x{address:X8} is not a {width}-byte store.");
            }

            _slots.TryAdd(address, new Slot(op));
        }
    }

    public IReadOnlyCollection<uint> Armed => _slots.Where(pair => !pair.Value.Disarmed).Select(pair => pair.Key).ToArray();

    public bool Exhausted => _stops >= _limits.MaxStops || _slots.Values.All(slot => slot.Disarmed);

    // Records one stop; returns true when the caller must remove the breakpoint.
    public bool Observe(PpuWriteStop stop)
    {
        if (!_slots.TryGetValue(stop.ProgramCounter, out var slot))
        {
            throw new PpuWatchIdentityException($"The emulator stopped at 0x{stop.ProgramCounter:X8}, which is not armed.");
        }

        if (stop.Word != slot.Op.Word)
        {
            // The code in memory is not the code that was analysed.
            throw new PpuWatchIdentityException($"The word at 0x{stop.ProgramCounter:X8} is {stop.Word:X8}, not {slot.Op.Word:X8}.");
        }

        if (stop.Gprs is not { Length: 32 } || stop.Fprs is not { Length: 32 })
        {
            throw new ArgumentException("A stop carries 32 general and 32 floating-point registers.");
        }

        _stops++;
        slot.Stops++;
        var known = slot.Op.TryGuestAddress(stop.Gprs, out var ea);
        // Before this store runs the address holds what earlier writes left.
        ObserveValue(stop.TargetBytes ?? (known && ea == _target ? stop.OldBytes : null));
        if (!known)
        {
            slot.OtherHits++;
        }
        else if (ea == _target)
        {
            slot.TargetHits++;
            var stored = Stored(slot.Op, stop);
            slot.Record(stored, Old(stop.OldBytes, slot.Op));
            slot.Pending = true;
            _last = (slot, stored);
            _expected = Memory(stored, slot.Op);
        }
        else
        {
            slot.OtherHits++;
            if (slot.OtherAddresses.Count < _limits.MaxOtherAddresses && !slot.OtherAddresses.Contains(ea))
            {
                slot.OtherAddresses.Add(ea);
            }
        }

        if (slot.TargetHits == 0 && slot.OtherHits >= _limits.MismatchesBeforeDisarm || slot.Stops >= _limits.MaxStopsPerStore)
        {
            slot.Disarmed = true;
        }

        return slot.Disarmed;
    }

    // The watched value read at any moment (a stop, the start, the end). A value
    // that differs from what the armed stores left is a change made elsewhere.
    public void ObserveValue(byte[]? bytes)
    {
        if (bytes is not { } b || b.Length != _width)
        {
            return;
        }

        var now = BigEndian(b);
        if (_expected is { } same && same == now && _last is { Slot.Pending: true } landed)
        {
            // The last write is there, as its registers said.
            landed.Slot.ConfirmedWrites++;
            landed.Slot.Pending = false;
        }
        else if (_expected is { } expected && expected != now)
        {
            var sign = CompareSigned(now, expected, _width);
            if (_width == 8 || sign == 0)
            {
                _unexplainedOther++;
            }
            else if (sign < 0)
            {
                _unexplainedDown++;
            }
            else
            {
                _unexplainedUp++;
            }

            // Whatever was pending did not survive to be seen.
            if (_last is { } last)
            {
                last.Slot.Pending = false;
            }
        }

        _expected = now;
    }

    // Whether the caller should single-step this store to see what it writes.
    public bool NeedsConfirmation(uint storeAddress, int perStore = 2) =>
        _slots.TryGetValue(storeAddress, out var slot) && slot.Pending && slot.ConfirmedWrites + slot.ContradictedWrites < perStore;

    // After a single step over the last target write: the bytes now at the
    // address (null: the step did not end where it should, nothing is claimed).
    public void ConfirmWrite(uint storeAddress, byte[]? written)
    {
        if (!_slots.TryGetValue(storeAddress, out var slot) || _last is not { } last || !ReferenceEquals(last.Slot, slot) || !slot.Pending)
        {
            return;
        }

        if (written is not { } b || b.Length != _width)
        {
            return;
        }

        slot.Pending = false;
        var now = BigEndian(b);
        if (now == Memory(last.Value, slot.Op))
        {
            slot.ConfirmedWrites++;
        }
        else
        {
            slot.ContradictedWrites++;
        }

        _expected = now;
    }

    public PpuWatchResult Result()
    {
        var all = _slots.Select(pair => pair.Value.Evidence(pair.Key, _width)).ToArray();
        var writers = all.Where(e => e.TargetHits > 0).OrderByDescending(e => e.TargetHits).ThenBy(e => e.StoreAddress).ToArray();
        var others = all.Where(e => e.TargetHits == 0 && e.OtherHits > 0).OrderBy(e => e.StoreAddress).ToArray();
        var verdict = writers.Length switch { 0 => PpuWriteVerdict.NoWriterSeen, 1 => PpuWriteVerdict.OneWriter, _ => PpuWriteVerdict.SeveralWriters };
        return new PpuWatchResult(verdict, writers, others, _stops, new PpuUnexplainedChanges(_unexplainedDown, _unexplainedUp, _unexplainedOther));
    }

    private ulong BigEndian(byte[] b) => _width switch
    {
        1 => b[0],
        2 => BinaryPrimitives.ReadUInt16BigEndian(b),
        4 => BinaryPrimitives.ReadUInt32BigEndian(b),
        _ => BinaryPrimitives.ReadUInt64BigEndian(b)
    };

    // The bytes a store leaves in memory, read big-endian.
    private ulong Memory(ulong stored, PpuInstruction op) => !op.ByteReversed ? stored : _width switch
    {
        2 => BinaryPrimitives.ReverseEndianness((ushort)stored),
        4 => BinaryPrimitives.ReverseEndianness((uint)stored),
        8 => BinaryPrimitives.ReverseEndianness(stored),
        _ => stored
    };

    private static int CompareSigned(ulong value, ulong old, int width)
    {
        var shift = 64 - 8 * width;
        return ((long)(value << shift) >> shift).CompareTo((long)(old << shift) >> shift);
    }

    // The value the store will write, as raw big-endian bits of the store width.
    private ulong Stored(PpuInstruction op, PpuWriteStop stop)
    {
        var raw = op.FloatingPoint ? stop.Fprs[op.DataRegister] : stop.Gprs[op.DataRegister];
        if (op.FloatingPoint && _width == 4)
        {
            // stfs rounds the double register to single precision (Book I 4.6.3).
            return BitConverter.SingleToUInt32Bits((float)BitConverter.UInt64BitsToDouble(raw));
        }

        return _width == 8 ? raw : raw & ((1UL << (8 * _width)) - 1);
    }

    // The value in memory as the store's own form reads it: a byte-reversed
    // store (stwbrx, sthbrx, stdbrx) keeps a little-endian value, so its old
    // bytes are compared with the register in that order.
    private ulong? Old(byte[]? bytes, PpuInstruction op) => bytes is { } b && b.Length == _width
        ? (_width, op.ByteReversed) switch
        {
            (1, _) => b[0],
            (2, false) => BinaryPrimitives.ReadUInt16BigEndian(b),
            (2, true) => BinaryPrimitives.ReadUInt16LittleEndian(b),
            (4, false) => BinaryPrimitives.ReadUInt32BigEndian(b),
            (4, true) => BinaryPrimitives.ReadUInt32LittleEndian(b),
            (_, false) => BinaryPrimitives.ReadUInt64BigEndian(b),
            _ => BinaryPrimitives.ReadUInt64LittleEndian(b)
        }
        : null;

    private static byte[] Bytes(uint word)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, word);
        return bytes;
    }

    private sealed class Slot(PpuInstruction op)
    {
        private readonly List<(ulong New, ulong? Old)> _writes = [];

        public PpuInstruction Op { get; } = op;
        public int TargetHits { get; set; }
        public int OtherHits { get; set; }
        public int Stops { get; set; }
        public bool Disarmed { get; set; }
        public List<uint> OtherAddresses { get; } = [];
        // Its last target write has not been seen in memory yet.
        public bool Pending { get; set; }
        public int ConfirmedWrites { get; set; }
        public int ContradictedWrites { get; set; }

        public void Record(ulong stored, ulong? old)
        {
            if (_writes.Count < 64)
            {
                _writes.Add((stored, old));
            }
        }

        public PpuWriterEvidence Evidence(uint address, int width)
        {
            var (effect, constant) = Classify();
            return new PpuWriterEvidence(address, Op.Word, TargetHits, OtherHits, OtherAddresses.ToArray(), effect, constant, Disarmed,
                ConfirmedWrites, ContradictedWrites, Shape(effect, width));
        }

        // What the written values look like, for the kind of cheat they suggest.
        private PpuWriteShape Shape(PpuWriteEffect effect, int width)
        {
            var known = _writes.Where(w => w.Old is not null && w.New != w.Old).Select(w => (w.New, Old: w.Old!.Value)).ToArray();
            if (known.Length == 0 || Op.FloatingPoint)
            {
                return effect == PpuWriteEffect.SetConstant ? PpuWriteShape.Constant : known.Length == 0 ? PpuWriteShape.Unknown : PpuWriteShape.Step;
            }

            if (known.All(w => w.New <= 1 && w.Old <= 1))
            {
                return PpuWriteShape.Flag;
            }

            // One write cannot tell a bit from a step (0 -> 4 is both); two or
            // more that only ever add (or only remove) bits can.
            if (known.Length >= 2 && known.All(w => (w.New & w.Old) == w.Old))
            {
                return PpuWriteShape.BitsSet;
            }

            if (known.Length >= 2 && known.All(w => (w.New & w.Old) == w.New))
            {
                return PpuWriteShape.BitsCleared;
            }

            if (effect == PpuWriteEffect.SetConstant)
            {
                var top = known[0].New;
                var shift = 64 - 8 * width;
                return known.All(w => (long)(w.Old << shift) >> shift < (long)(top << shift) >> shift) ? PpuWriteShape.RaisedToConstant : PpuWriteShape.Constant;
            }

            return PpuWriteShape.Step;
        }

        // Direction from old to new. A constant that differs from the old value
        // at least once, while the old values differ, is a reset or a set.
        private (PpuWriteEffect, ulong?) Classify()
        {
            var known = _writes.Where(w => w.Old is not null).Select(w => (w.New, Old: w.Old!.Value)).ToArray();
            if (known.Length == 0)
            {
                return (PpuWriteEffect.None, null);
            }

            if (known.All(w => w.New == w.Old))
            {
                return (PpuWriteEffect.Unchanged, null);
            }

            // The same new value written over different old values is a set or a
            // reset. One write, or the same old value every time, cannot tell a set
            // from a step and is classified by its direction below.
            if (known.Length >= 2 && known.Select(w => w.New).Distinct().Count() == 1 && known.Select(w => w.Old).Distinct().Count() > 1)
            {
                return (PpuWriteEffect.SetConstant, known[0].New);
            }

            var signs = known.Where(w => w.New != w.Old).Select(w => Compare(w.New, w.Old, Op)).Distinct().ToArray();
            return signs.Length == 1 ? (signs[0] < 0 ? PpuWriteEffect.Decrease : PpuWriteEffect.Increase, null) : (PpuWriteEffect.Mixed, null);
        }

        private static int Compare(ulong value, ulong old, PpuInstruction op)
        {
            if (op.FloatingPoint)
            {
                double a, b;
                if (op.AccessWidth == 4)
                {
                    a = BitConverter.UInt32BitsToSingle((uint)value);
                    b = BitConverter.UInt32BitsToSingle((uint)old);
                }
                else
                {
                    a = BitConverter.UInt64BitsToDouble(value);
                    b = BitConverter.UInt64BitsToDouble(old);
                }

                return a.CompareTo(b);
            }

            // Integers are compared as signed values of the store width.
            var shift = 64 - 8 * op.AccessWidth;
            return ((long)(value << shift) >> shift).CompareTo((long)(old << shift) >> shift);
        }
    }
}
