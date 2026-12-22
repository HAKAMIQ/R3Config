using System.Buffers.Binary;
using R3Config.Svc.Discovery;

namespace R3Config.Tests;

// R3-W: runtime confirmation of R3-C from execution-breakpoint stops. Every stop
// here is synthetic (registers and old bytes as the RPCS3 GDB stub reports them
// before the store runs). No emulator is started.
internal static class PpuWriteWatchT
{
    private const uint Health = 0x0002_0000;
    private const uint Ammo = 0x0002_0010;
    private const uint Decrement = 0x0001_005C;   // stw r9,0(r3)
    private const uint Reset = 0x0001_0054;       // stw r9,0(r3) after mr r9,r4
    private const uint Decoy = 0x0001_0100;       // stw r9,8(r4), writes elsewhere

    public static void Run()
    {
        ExclusiveDecrease();
        SharedStoreIsMarked();
        ResetIsASet();
        DecoyIsDisarmed();
        IdentityIsChecked();
        FloatAndIndexed();
        Limits();
        Decision();
        WrittenMatchesPredicted();
        UnwatchedWriterIsSeen();
        Shapes();
        ByteReversed();
        Classes();
        Console.WriteLine("PASS: R3-W confirms the writer by its exact effective address, marks shared stores and resets, and disarms decoys.");
    }

    private static void ExclusiveDecrease()
    {
        var watch = new PpuWriteWatch([(Decrement, Stw(9, 3, 0)), (Decoy, Stw(9, 4, 8))], Health, 4);
        for (var v = 100u; v > 95; v--)
        {
            Assert(!watch.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: v - 1, old: v)), "A writer of the target stays armed.");
        }

        var result = watch.Result();
        Assert(result.Verdict == PpuWriteVerdict.OneWriter && result.Writers[0].StoreAddress == Decrement, "The store that wrote the address is the writer.");
        Assert(result.Writers[0] is { Effect: PpuWriteEffect.Decrease, Shared: false, TargetHits: 5 }, "Five decreasing writes, nothing else written.");
        Assert(result.Others.Count == 0 && result.Stops == 5, "The decoy never ran, so it is not evidence.");
    }

    // The same instruction decrements health and ammunition: a patch on it
    // would change both values.
    private static void SharedStoreIsMarked()
    {
        var watch = new PpuWriteWatch([(Decrement, Stw(9, 3, 0))], Health, 4);
        watch.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 99, old: 100));
        watch.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Ammo, r9: 29, old: 30));
        watch.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Ammo, r9: 28, old: 29));
        watch.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 98, old: 99));
        var writer = watch.Result().Writers.Single();
        Assert(writer.Shared && writer.OtherHits == 2 && writer.OtherAddresses.SequenceEqual([Ammo]) && writer.Effect == PpuWriteEffect.Decrease,
            "A writer that also wrote another address is shared, and the other address is named.");
    }

    private static void ResetIsASet()
    {
        var watch = new PpuWriteWatch([(Reset, Stw(9, 3, 0)), (Decrement, Stw(9, 3, 0))], Health, 4);
        watch.Observe(Stop(Reset, Stw(9, 3, 0), r3: Health, r9: 100, old: 0));
        watch.Observe(Stop(Reset, Stw(9, 3, 0), r3: Health, r9: 100, old: 3));
        watch.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 41, old: 42));
        var result = watch.Result();
        Assert(result.Verdict == PpuWriteVerdict.SeveralWriters, "Two stores wrote the value.");
        var reset = result.Writers.Single(w => w.StoreAddress == Reset);
        Assert(reset is { Effect: PpuWriteEffect.SetConstant, ConstantValue: 100 }, "The same value over different old values is a reset to 100.");
        var single = new PpuWriteWatch([(Reset, Stw(9, 3, 0))], Health, 4);
        single.Observe(Stop(Reset, Stw(9, 3, 0), r3: Health, r9: 100, old: 0));
        Assert(single.Result().Writers[0].Effect == PpuWriteEffect.Increase, "One write cannot prove a set; it only has a direction.");
    }

    private static void DecoyIsDisarmed()
    {
        var limits = new PpuWatchLimits(MismatchesBeforeDisarm: 3, MaxStopsPerStore: 8);
        var watch = new PpuWriteWatch([(Decoy, Stw(9, 4, 8)), (Decrement, Stw(9, 3, 0))], Health, 4, limits);
        var disarmed = false;
        for (var i = 0u; i < 3; i++)
        {
            disarmed = watch.Observe(Stop(Decoy, Stw(9, 4, 8), r4: 0x0003_0000 + 0x40 * i, r9: 7, old: 8));
        }

        Assert(disarmed && !watch.Armed.Contains(Decoy) && watch.Armed.Contains(Decrement), "A store that keeps writing elsewhere is disarmed after the limit.");
        var other = watch.Result().Others.Single();
        Assert(other.OtherHits == 3 && other.OtherAddresses.Count == 3 && other.Disarmed, "The decoy's addresses are kept as evidence.");
        Assert(watch.Result().Verdict == PpuWriteVerdict.NoWriterSeen, "No writer was seen yet.");
    }

    private static void IdentityIsChecked()
    {
        var watch = new PpuWriteWatch([(Decrement, Stw(9, 3, 0))], Health, 4);
        Assert(Throws<PpuWatchIdentityException>(() => watch.Observe(Stop(Decrement, Stw(8, 3, 0), r3: Health, r9: 1, old: 2))),
            "Another word at the store's address is code that was not analysed.");
        Assert(Throws<PpuWatchIdentityException>(() => watch.Observe(Stop(Decoy, Stw(9, 3, 0), r3: Health, r9: 1, old: 2))),
            "A stop at an address that was never armed is refused.");
        Assert(Throws<ArgumentException>(() => _ = new PpuWriteWatch([(Decrement, Lwz(9, 3, 0))], Health, 4)), "A load is not a store.");
        Assert(Throws<ArgumentException>(() => _ = new PpuWriteWatch([(Decrement, Stw(9, 3, 0))], Health, 2)), "A 4-byte store cannot write a 2-byte value.");
    }

    private static void FloatAndIndexed()
    {
        const uint stfs = 0x0001_0200;
        var watch = new PpuWriteWatch([(stfs, Stfs(0, 31, 0x1C))], Health, 4);
        var gprs = new ulong[32];
        var fprs = new ulong[32];
        gprs[31] = Health - 0x1C;
        fprs[0] = BitConverter.DoubleToUInt64Bits(87.5);
        watch.Observe(new PpuWriteStop(stfs, Stfs(0, 31, 0x1C), gprs, fprs, Be(BitConverter.SingleToUInt32Bits(100f))));
        Assert(watch.Result().Writers.Single().Effect == PpuWriteEffect.Decrease, "stfs stores the single-precision value of its double register.");

        const uint stwx = 0x0001_0300;
        var indexed = new PpuWriteWatch([(stwx, Stwx(9, 3, 4))], Health, 4);
        var x = new ulong[32];
        x[3] = 0x0002_0000 - 0x100;
        x[4] = 0x100;
        x[9] = 5;
        indexed.Observe(new PpuWriteStop(stwx, Stwx(9, 3, 4), x, new ulong[32], Be(6)));
        Assert(indexed.Result().Verdict == PpuWriteVerdict.OneWriter, "stwx writes rA + rB.");
    }

    private static void Limits()
    {
        Assert(Throws<ArgumentException>(() => _ = new PpuWriteWatch([], Health, 4, new PpuWatchLimits(MismatchesBeforeDisarm: 0))), "Limits are checked.");
        var watch = new PpuWriteWatch([(Decrement, Stw(9, 3, 0))], Health, 4, new PpuWatchLimits(MismatchesBeforeDisarm: 1, MaxStopsPerStore: 2, MaxStops: 10));
        watch.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 9, old: 10));
        Assert(watch.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 8, old: 9)) && watch.Exhausted,
            "A writer is disarmed after its stop budget, so a hot store cannot stall the game.");
    }

    private static void Decision()
    {
        // A respawn sets 100, a hit takes 1, the next respawn sets 100 again: every
        // change of the value is explained by an armed store.
        var watch = new PpuWriteWatch([(Reset, Stw(9, 3, 0)), (Decrement, Stw(9, 3, 0))], Health, 4);
        watch.Observe(Stop(Reset, Stw(9, 3, 0), r3: Health, r9: 100, old: 0));
        watch.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 99, old: 100));
        var once = PpuWriterDecision.Decide(watch.Result(), PpuValueChange.Decrease);
        Assert(once.Refusal == PpuWriterRefusal.TooFewWrites, "One write is not repeated evidence.");
        watch.Observe(Stop(Reset, Stw(9, 3, 0), r3: Health, r9: 100, old: 99));
        watch.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 99, old: 100));
        Assert(watch.Result().Unexplained is { Total: 0 }, "Every change came from an armed store.");
        var ok = PpuWriterDecision.Decide(watch.Result(), PpuValueChange.Decrease);
        Assert(ok.DraftAllowed && ok.Writer!.StoreAddress == Decrement && ok.Resets.Single().StoreAddress == Reset,
            "The decreasing store is drafted; the reset is named, not drafted.");
        Assert(PpuWriterDecision.Decide(watch.Result(), PpuValueChange.Unknown).Refusal == PpuWriterRefusal.DirectionUnknown, "No direction, no draft.");
        Assert(PpuWriterDecision.Decide(watch.Result(), PpuValueChange.Increase).Refusal == PpuWriterRefusal.NoWriterInDirection,
            "A one-off reset upwards is not an increasing writer.");

        var shared = new PpuWriteWatch([(Decrement, Stw(9, 3, 0))], Health, 4);
        shared.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 99, old: 100));
        shared.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 98, old: 99));
        shared.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Ammo, r9: 29, old: 30));
        Assert(PpuWriterDecision.Decide(shared.Result(), PpuValueChange.Decrease).Refusal == PpuWriterRefusal.SharedStore,
            "A store that also lowers ammunition is never drafted for health.");

        var two = new PpuWriteWatch([(Decrement, Stw(9, 3, 0)), (Decoy, Stw(9, 4, 8))], Health, 4);
        for (var v = 100u; v > 98; v--)
        {
            two.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: v - 1, old: v));
            two.Observe(Stop(Decoy, Stw(9, 4, 8), r4: Health - 8, r9: v - 2, old: v - 1));
        }

        Assert(PpuWriterDecision.Decide(two.Result(), PpuValueChange.Decrease).Refusal == PpuWriterRefusal.SeveralWritersInDirection,
            "Two stores lowering the value: the program does not guess.");
    }

    // The registers predict a value; a single step shows what landed.
    private static void WrittenMatchesPredicted()
    {
        var watch = new PpuWriteWatch([(Decrement, Stw(9, 3, 0))], Health, 4);
        watch.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 99, old: 100));
        Assert(watch.NeedsConfirmation(Decrement), "A fresh target write asks for a step.");
        watch.ConfirmWrite(Decrement, Be(99));
        Assert(!watch.NeedsConfirmation(Decrement), "A confirmed write needs no second step until the next one.");
        watch.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 98, old: 99));
        watch.ConfirmWrite(Decrement, Be(50));
        var writer = watch.Result().Writers.Single();
        Assert(writer is { ConfirmedWrites: 1, ContradictedWrites: 1 }, "One write landed as predicted, one did not.");
        Assert(PpuWriterDecision.Decide(watch.Result(), PpuValueChange.Decrease).Refusal == PpuWriterRefusal.WriteContradicted,
            "A store that did not write what its registers said is never drafted.");

        // Without a step, the next stop's old value confirms the previous write.
        var next = new PpuWriteWatch([(Decrement, Stw(9, 3, 0))], Health, 4);
        next.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 99, old: 100));
        Assert(PpuWriterDecision.Decide(next.Result(), PpuValueChange.Decrease, requireConfirmed: true).Refusal == PpuWriterRefusal.TooFewWrites,
            "Too few writes still comes first.");
        next.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 98, old: 99));
        var unseen = PpuWriterDecision.Decide(next.Result(), PpuValueChange.Decrease, requireConfirmed: true);
        Assert(next.Result().Writers[0].ConfirmedWrites == 1 && unseen.DraftAllowed, "The first write was found in memory by the second stop.");
        var never = new PpuWriteWatch([(Decrement, Stw(9, 3, 0))], Health, 4);
        never.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 99, old: 100));
        never.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 97, old: 98));
        Assert(PpuWriterDecision.Decide(never.Result(), PpuValueChange.Decrease, requireConfirmed: true).Refusal is PpuWriterRefusal.WriteNotConfirmed or PpuWriterRefusal.UnwatchedWriter,
            "No write was ever seen landing: the program asks for proof.");
    }

    // The value dropped while no armed store ran: its writer is not a candidate.
    private static void UnwatchedWriterIsSeen()
    {
        var watch = new PpuWriteWatch([(Decrement, Stw(9, 3, 0)), (Decoy, Stw(9, 4, 8))], Health, 4);
        watch.ObserveValue(Be(100));
        watch.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 99, old: 100));
        watch.Observe(Stop(Decoy, Stw(9, 4, 8), r4: 0x3_0000, r9: 1, old: 2) with { TargetBytes = Be(90) });
        watch.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: 89, old: 90));
        var result = watch.Result();
        Assert(result.Unexplained is { Down: 1, Up: 0 }, "99 -> 90 with no armed store running is one unexplained decrease.");
        Assert(PpuWriterDecision.Decide(result, PpuValueChange.Decrease).Refusal == PpuWriterRefusal.UnwatchedWriter,
            "Patching the one store seen would not hold a value that something else also lowers.");
        Assert(PpuWriterDecision.Decide(result, PpuValueChange.Increase).Refusal == PpuWriterRefusal.NoWriterInDirection, "No increasing writer either way.");
        watch.ObserveValue(Be(89));
        Assert(watch.Result().Unexplained!.Total == 1 && watch.Result().Writers[0].ConfirmedWrites >= 1, "A final read that agrees adds nothing and confirms the last write.");
    }

    private static void Shapes()
    {
        Assert(ShapeOf((0, 1), (1, 0), (0, 1)) == PpuWriteShape.Flag, "Only 0 and 1: a flag.");
        Assert(ShapeOf((0x10, 0x11), (0x11, 0x31)) == PpuWriteShape.BitsSet, "Bits only added: an unlock word.");
        Assert(ShapeOf((0x31, 0x21), (0x21, 0x20)) == PpuWriteShape.BitsCleared, "Bits only removed.");
        Assert(ShapeOf((100, 99), (99, 98)) == PpuWriteShape.Step, "A countdown is a step.");
        Assert(ShapeOf((0, 4)) == PpuWriteShape.Step, "One write of 0 -> 4 cannot be called a bit.");
        Assert(ShapeOf((3, 100), (57, 100)) == PpuWriteShape.RaisedToConstant, "Refilled to the largest value: a reset.");
        Assert(ShapeOf((300, 30), (12, 30)) == PpuWriteShape.Constant, "A fixed value below an old one is an assignment, not a refill.");
    }

    private static PpuWriteShape ShapeOf(params (uint Old, uint New)[] writes)
    {
        var watch = new PpuWriteWatch([(Decrement, Stw(9, 3, 0))], Health, 4);
        foreach (var (old, value) in writes)
        {
            watch.Observe(Stop(Decrement, Stw(9, 3, 0), r3: Health, r9: value, old: old));
        }

        return watch.Result().Writers.Single().Shape;
    }

    // stwbrx keeps the register's bytes in reverse: the old value is read that way.
    private static void ByteReversed()
    {
        const uint stwbrx = 0x0001_0400;
        var word = (31u << 26) | (9u << 21) | (3u << 16) | (4u << 11) | (662u << 1);
        var watch = new PpuWriteWatch([(stwbrx, word)], Health, 4);
        var gprs = new ulong[32];
        gprs[3] = Health;
        gprs[9] = 99;
        var old = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(old, 100);
        watch.Observe(new PpuWriteStop(stwbrx, word, gprs, new ulong[32], old));
        var stepped = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(stepped, 99);
        watch.ConfirmWrite(stwbrx, stepped);
        Assert(watch.Result().Writers.Single() is { Effect: PpuWriteEffect.Decrease, ConfirmedWrites: 1 },
            "100 -> 99 in little-endian memory is a decrease, and the reversed bytes are what landed.");
    }

    private static void Classes()
    {
        static PpuWriterEvidence W(PpuWriteEffect effect, PpuWriteShape shape, int other = 0) =>
            new(Decrement, 0, 3, other, [], effect, null, false, 1, 0, shape);
        Assert(PpuCheatClassifier.Of(W(PpuWriteEffect.Decrease, PpuWriteShape.Step)) == PpuCheatKind.ValueModification, "A step is a value change.");
        Assert(PpuCheatClassifier.Of(W(PpuWriteEffect.Decrease, PpuWriteShape.Step, other: 2)) == PpuCheatKind.SharedStore, "Shared comes first.");
        Assert(PpuCheatClassifier.Of(W(PpuWriteEffect.SetConstant, PpuWriteShape.RaisedToConstant)) == PpuCheatKind.Reset, "A refill is a reset.");
        Assert(PpuCheatClassifier.Of(W(PpuWriteEffect.SetConstant, PpuWriteShape.Constant)) == PpuCheatKind.ConstantAssignment, "A set value.");
        Assert(PpuCheatClassifier.Of(W(PpuWriteEffect.Mixed, PpuWriteShape.Flag)) == PpuCheatKind.FlagModification, "0/1 is a flag.");
        Assert(PpuCheatClassifier.Of(W(PpuWriteEffect.Increase, PpuWriteShape.BitsSet)) == PpuCheatKind.AbilityUnlock, "Bits set are an unlock.");
        var empty = new PpuWatchResult(PpuWriteVerdict.NoWriterSeen, [], [], 0);
        var none = new PpuWriterDecision(PpuWriterRefusal.NoWriterSeen, null, []);
        var branch = new PpuBranchConsumer(0x1_0000, 0x1_0004, 0x1_0008, 0x4182_0010);
        Assert(PpuCheatClassifier.Classify(empty, none, [branch]) is { Kind: PpuCheatKind.ControlFlowPatch, Draftable: false },
            "No writer but a branch on the value: the cheat is a branch patch, not a store patch.");
        Assert(PpuCheatClassifier.Classify(empty, none, []).Kind == PpuCheatKind.Unknown, "Nothing seen, nothing claimed.");

        // A flag or bits that this store only clears can be kept; a store that
        // sets them, or moves them both ways, cannot simply be removed.
        static bool Draftable(PpuWriterEvidence writer) =>
            PpuCheatClassifier.Classify(new(PpuWriteVerdict.OneWriter, [writer], [], 3), new(PpuWriterRefusal.None, writer, []), []).Draftable;
        Assert(Draftable(W(PpuWriteEffect.Decrease, PpuWriteShape.Flag)) && Draftable(W(PpuWriteEffect.Decrease, PpuWriteShape.BitsCleared)) &&
               !Draftable(W(PpuWriteEffect.Increase, PpuWriteShape.Flag)) && !Draftable(W(PpuWriteEffect.Mixed, PpuWriteShape.Flag)) &&
               !Draftable(W(PpuWriteEffect.SetConstant, PpuWriteShape.Constant)) && !Draftable(W(PpuWriteEffect.Decrease, PpuWriteShape.Flag, other: 1)),
            "Only a store that lowers the value has a draft.");
    }

    private static PpuWriteStop Stop(uint pc, uint word, ulong r3 = 0, ulong r4 = 0, ulong r9 = 0, uint old = 0)
    {
        var gprs = new ulong[32];
        gprs[3] = r3;
        gprs[4] = r4;
        gprs[9] = r9;
        return new PpuWriteStop(pc, word, gprs, new ulong[32], Be(old));
    }

    private static byte[] Be(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static uint D(uint opcode, int rt, int ra, int value) => unchecked((opcode << 26) | ((uint)rt << 21) | ((uint)ra << 16) | (ushort)(short)value);

    private static uint Stw(int rs, int ra, int offset) => D(36, rs, ra, offset);

    private static uint Lwz(int rt, int ra, int offset) => D(32, rt, ra, offset);

    private static uint Stfs(int frs, int ra, int offset) => D(52, frs, ra, offset);

    private static uint Stwx(int rs, int ra, int rb) => (31u << 26) | ((uint)rs << 21) | ((uint)ra << 16) | ((uint)rb << 11) | (151u << 1);

    private static bool Throws<T>(Action action) where T : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (T)
        {
            return true;
        }
    }

    private static void Assert(bool condition, string message) => TestAssert.Assert(condition, message);
}
