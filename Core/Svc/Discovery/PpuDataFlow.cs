using System.Buffers.Binary;

namespace R3Config.Svc.Discovery;

// What an instruction does to the registers that a stored value can come from.
// Only the forms below are understood; any other encoding is Opaque, and a
// backward search stops there because it cannot tell which register it wrote.
public enum PpuOperationKind
{
    Opaque,
    // Writes its destination with a value that is not followed further.
    Other,
    NoRegister,
    Load,
    Store,
    LoadImmediate,
    AddImmediate,
    Add,
    Subtract,
    SubtractFromImmediate,
    Negate,
    Multiply,
    Divide,
    Move,
    Convert,
    Logical,
    Compare,
    Select,
    FloatAdd,
    FloatSubtract,
    FloatMultiply,
    FloatMultiplyAdd,
    FloatDivide,
    Branch,
    ConditionalBranch,
    Call,
    Return
}

// One register: a general purpose one (r0-r31) or a floating point one (f0-f31).
public readonly record struct PpuRegister(int Number, bool FloatingPoint)
{
    public static readonly PpuRegister None = new(-1, false);

    public bool IsNone => Number < 0;

    // Registers that a call may change (64-bit PowerPC ELF ABI): r0, r3-r12,
    // f0-f13. The others keep their values across a call.
    public bool Volatile => !IsNone && (FloatingPoint ? Number <= 13 : Number is 0 or (>= 3 and <= 12));

    public override string ToString() => IsNone ? "-" : (FloatingPoint ? "f" : "r") + Number;
}

// Destination, sources and immediate of one instruction. For a store the
// destination is none and the first source is the stored register.
public readonly record struct PpuOperation(
    uint Address,
    uint Word,
    PpuOperationKind Kind,
    PpuRegister Destination,
    PpuRegister First,
    PpuRegister Second,
    long Immediate = 0,
    bool HasImmediate = false,
    PpuInstruction Access = default)
{
    public bool Writes(PpuRegister register) =>
        !Destination.IsNone && Destination == register ||
        // An update form also writes its base register.
        Access.Update && !register.FloatingPoint && Access.BaseRegister == register.Number;

    public bool EndsBlock => Kind is PpuOperationKind.Branch or PpuOperationKind.Return;
}

// Power ISA Book I: fixed-point (3.3), floating-point (4.6) and branch (2.4)
// forms, decoded only as far as data flow needs. The decoder never claims what
// a game means by an instruction.
public static class PpuDataFlow
{
    public const uint Nop = 0x6000_0000;

    public static PpuOperation Decode(uint address, uint word)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, word);
        var access = PpuDecoder.Decode(address, bytes);
        var opcode = word >> 26;
        var d = (int)((word >> 21) & 31);
        var a = (int)((word >> 16) & 31);
        var b = (int)((word >> 11) & 31);
        var simm = (long)unchecked((short)word);
        var uimm = (long)(word & 0xFFFF);
        var shape = new PpuOperation(address, word, PpuOperationKind.Opaque, PpuRegister.None, PpuRegister.None, PpuRegister.None);
        if (access.Kind is PpuInstructionKind.Load or PpuInstructionKind.Store)
        {
            var data = new PpuRegister(access.DataRegister, access.FloatingPoint);
            var basis = access.BaseRegister == 0 && !access.Update ? PpuRegister.None : Gpr(access.BaseRegister);
            return access.Kind == PpuInstructionKind.Load
                ? shape with { Kind = PpuOperationKind.Load, Destination = data, First = basis, Access = access }
                : shape with { Kind = PpuOperationKind.Store, First = data, Second = basis, Access = access };
        }

        return opcode switch
        {
            7 => Arith(shape, PpuOperationKind.Multiply, d, a, simm),
            8 => Arith(shape, PpuOperationKind.SubtractFromImmediate, d, a, simm),
            10 or 11 => shape with { Kind = PpuOperationKind.Compare, First = Gpr(a), Immediate = opcode == 10 ? uimm : simm, HasImmediate = true },
            12 or 13 => Arith(shape, PpuOperationKind.AddImmediate, d, a, simm),
            14 or 15 => a == 0
                ? shape with { Kind = PpuOperationKind.LoadImmediate, Destination = Gpr(d), Immediate = opcode == 14 ? simm : simm << 16, HasImmediate = true }
                : Arith(shape, PpuOperationKind.AddImmediate, d, a, opcode == 14 ? simm : simm << 16),
            16 => Branching(shape, word, conditional: true),
            18 => Branching(shape, word, conditional: false),
            19 => Indirect(shape, word),
            // Rotates and logical immediates write rA from rS.
            20 or 21 or 23 or 30 => shape with { Kind = PpuOperationKind.Logical, Destination = Gpr(a), First = Gpr(d), Second = opcode == 20 ? Gpr(a) : PpuRegister.None },
            24 when word == Nop => shape with { Kind = PpuOperationKind.NoRegister },
            24 or 25 or 26 or 27 or 28 or 29 => shape with
            {
                Kind = PpuOperationKind.Logical, Destination = Gpr(a), First = Gpr(d), Immediate = opcode is 24 or 26 or 28 ? uimm : uimm << 16, HasImmediate = true
            },
            31 => Extended(shape, word, d, a, b),
            59 or 63 => Floating(shape, word, opcode, d, a, b),
            // Vector, trap and system call forms change no GPR or FPR.
            2 or 3 or 4 or 17 => shape with { Kind = PpuOperationKind.NoRegister },
            _ => shape
        };
    }

    private static PpuRegister Gpr(int number) => new(number, false);

    private static PpuRegister Fpr(int number) => new(number, true);

    private static PpuOperation Arith(PpuOperation shape, PpuOperationKind kind, int d, int a, long immediate) =>
        shape with { Kind = kind, Destination = Gpr(d), First = Gpr(a), Immediate = immediate, HasImmediate = true };

    private static PpuOperation Branching(PpuOperation shape, uint word, bool conditional)
    {
        if ((word & 1) != 0)
        {
            return shape with { Kind = PpuOperationKind.Call };
        }

        // BO with bit 0x14 set branches always.
        var always = !conditional || (((word >> 21) & 0x14) == 0x14);
        return shape with { Kind = always ? PpuOperationKind.Branch : PpuOperationKind.ConditionalBranch };
    }

    private static PpuOperation Indirect(PpuOperation shape, uint word)
    {
        var xo = (word >> 1) & 0x3FF;
        if (xo is not (16 or 528))
        {
            // Condition register logic and isync change no GPR or FPR.
            return shape with { Kind = PpuOperationKind.NoRegister };
        }

        if ((word & 1) != 0)
        {
            return shape with { Kind = PpuOperationKind.Call };
        }

        var always = ((word >> 21) & 0x14) == 0x14;
        return shape with { Kind = always ? PpuOperationKind.Return : PpuOperationKind.ConditionalBranch };
    }

    private static PpuOperation Extended(PpuOperation shape, uint word, int d, int a, int b)
    {

        var xo = (word >> 1) & 0x3FF;
        var arithmetic = (word >> 1) & 0x1FF;
        var kind = arithmetic switch
        {
            266 or 10 or 138 => PpuOperationKind.Add,
            40 or 8 or 136 => PpuOperationKind.Subtract,
            202 or 234 => PpuOperationKind.Add,
            200 or 232 => PpuOperationKind.Subtract,
            104 => PpuOperationKind.Negate,
            235 or 233 or 75 or 11 or 73 or 9 => PpuOperationKind.Multiply,
            491 or 459 or 489 or 457 => PpuOperationKind.Divide,
            _ => PpuOperationKind.Opaque
        };
        if (kind != PpuOperationKind.Opaque)
        {
            // subf rD,rA,rB is rB - rA: First is the minuend.
            return kind == PpuOperationKind.Subtract
                ? shape with { Kind = kind, Destination = Gpr(d), First = Gpr(b), Second = arithmetic is 200 or 232 ? PpuRegister.None : Gpr(a) }
                : shape with { Kind = kind, Destination = Gpr(d), First = Gpr(a), Second = arithmetic is 202 or 234 or 104 ? PpuRegister.None : Gpr(b) };
        }

        switch (xo)
        {
            case 0 or 32:
                return shape with { Kind = PpuOperationKind.Compare, First = Gpr(a), Second = Gpr(b) };
            case 444 when d == b:
                return shape with { Kind = PpuOperationKind.Move, Destination = Gpr(a), First = Gpr(d) };
            case 922 or 954 or 986:
                return shape with { Kind = PpuOperationKind.Convert, Destination = Gpr(a), First = Gpr(d) };
            case 28 or 60 or 444 or 124 or 316 or 284 or 412 or 476 or 24 or 536 or 792 or 27 or 539 or 794:
                return shape with { Kind = PpuOperationKind.Logical, Destination = Gpr(a), First = Gpr(d), Second = Gpr(b) };
            case 824 or 826 or 827 or 26 or 58:
                return shape with { Kind = PpuOperationKind.Logical, Destination = Gpr(a), First = Gpr(d) };
            case 19 or 339 or 371:
                return shape with { Kind = PpuOperationKind.Other, Destination = Gpr(d) };
            case 144 or 467 or 598 or 854 or 86 or 54 or 278 or 246 or 1014 or 982 or 150 or 214:
                // mtcrf, mtspr, sync, eieio and cache hints write no GPR or FPR
                // (stwcx. and stdcx. are 150 and 214 and are not plain stores).
                return shape with { Kind = PpuOperationKind.NoRegister };
            default:
                return shape;
        }
    }

    private static PpuOperation Floating(PpuOperation shape, uint word, uint opcode, int d, int a, int b)
    {
        var c = (int)((word >> 6) & 31);
        var form = (word >> 1) & 31;
        var kind = form switch
        {
            21 => PpuOperationKind.FloatAdd,
            20 => PpuOperationKind.FloatSubtract,
            25 => PpuOperationKind.FloatMultiply,
            18 => PpuOperationKind.FloatDivide,
            28 or 29 or 30 or 31 => PpuOperationKind.FloatMultiplyAdd,
            23 when opcode == 63 => PpuOperationKind.Select,
            _ => PpuOperationKind.Opaque
        };
        if (kind != PpuOperationKind.Opaque)
        {
            var second = kind == PpuOperationKind.FloatMultiply ? Fpr(c) : Fpr(b);
            return shape with { Kind = kind, Destination = Fpr(d), First = Fpr(a), Second = second };
        }

        if (opcode == 59)
        {
            return shape;
        }

        return ((word >> 1) & 0x3FF) switch
        {
            0 or 32 => shape with { Kind = PpuOperationKind.Compare, First = Fpr(a), Second = Fpr(b) },
            72 => shape with { Kind = PpuOperationKind.Move, Destination = Fpr(d), First = Fpr(b) },
            12 or 14 or 15 or 814 or 815 or 846 or 40 or 264 or 136 => shape with { Kind = PpuOperationKind.Convert, Destination = Fpr(d), First = Fpr(b) },
            583 => shape with { Kind = PpuOperationKind.Other, Destination = Fpr(d) },
            711 or 38 or 70 or 134 or 64 => shape with { Kind = PpuOperationKind.NoRegister },
            _ => shape
        };
    }
}
