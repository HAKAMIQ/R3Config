using System.Buffers.Binary;

namespace R3Config.Svc.Discovery;

public enum PpuInstructionKind
{
    Unknown,
    Load,
    Store,
    AddImmediate,
    Branch,
    BranchConditional,
    BranchLinkRegister,
    BranchCountRegister
}

public readonly record struct PpuSuccessors(
    uint? BranchTarget,
    uint? FallThrough,
    uint? LinkAddress,
    bool Indirect);

public readonly record struct PpuInstruction(
    uint Address,
    uint Word,
    PpuInstructionKind Kind,
    int DataRegister = -1,
    int BaseRegister = -1,
    int IndexRegister = -1,
    int Displacement = 0,
    int AccessWidth = 0,
    bool Update = false,
    bool FloatingPoint = false,
    int BranchOptions = -1,
    int ConditionBit = -1,
    bool Absolute = false,
    bool Link = false,
    bool ByteReversed = false)
{
    public bool TryGuestAddress(ReadOnlySpan<ulong> registers, out uint address)
    {
        address = 0;
        if (Kind is not (PpuInstructionKind.Load or PpuInstructionKind.Store) || registers.Length != 32)
        {
            return false;
        }

        var basis = BaseRegister == 0 ? 0UL : registers[BaseRegister];
        var delta = IndexRegister < 0 ? unchecked((ulong)(long)Displacement) : registers[IndexRegister];
        // The PPU adds 64-bit effective addresses using modulo arithmetic.
        // Only addresses representable in the PS3 guest memory model survive.
        var effective = unchecked(basis + delta);
        if (effective > uint.MaxValue || effective + (uint)AccessWidth > (1UL << 32))
        {
            return false;
        }

        address = (uint)effective;
        return true;
    }

    public PpuSuccessors Successors()
    {
        var next = ToGuestAddress((long)Address + 4);
        if (Kind == PpuInstructionKind.Unknown)
        {
            return default;
        }

        if (Kind is not (PpuInstructionKind.Branch or PpuInstructionKind.BranchConditional or
                        PpuInstructionKind.BranchLinkRegister or PpuInstructionKind.BranchCountRegister))
        {
            return new PpuSuccessors(null, next, null, false);
        }

        var indirect = Kind is PpuInstructionKind.BranchLinkRegister or PpuInstructionKind.BranchCountRegister;
        var target = indirect ? null : ToGuestAddress((Absolute ? 0L : Address) + Displacement);
        var conditional = Kind != PpuInstructionKind.Branch && (BranchOptions & 0x14) != 0x14;
        return new PpuSuccessors(target, conditional ? next : null, Link ? next : null, indirect);
    }

    private static uint? ToGuestAddress(long address) =>
        address is >= 0 and <= uint.MaxValue ? (uint)address : null;
}

// Common PPE forms from Power ISA Book I, sections 1.6, 2.5, 3.3 and 3.4.
// Unknown encodings stop static traversal. Decoding does not establish what a
// game uses an instruction for and cannot create or apply a patch.
public static class PpuDecoder
{
    public static PpuInstruction Decode(uint address, ReadOnlySpan<byte> bytes)
    {
        if (address % 4 != 0 || bytes.Length != 4)
        {
            throw new ArgumentException("A PPU instruction is exactly four bytes at a word-aligned address.");
        }

        var word = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        var opcode = word >> 26;
        var data = (int)((word >> 21) & 31);
        var basis = (int)((word >> 16) & 31);
        var immediate = unchecked((short)word);
        var shape = new PpuInstruction(address, word, PpuInstructionKind.Unknown);
        return opcode switch
        {
            14 or 15 => shape with
            {
                Kind = PpuInstructionKind.AddImmediate,
                DataRegister = data,
                BaseRegister = basis,
                Displacement = opcode == 14 ? immediate : immediate << 16
            },
            16 => Branch(shape, PpuInstructionKind.BranchConditional,
                unchecked((short)(word & 0xFFFC)), data, basis),
            18 => Branch(shape, PpuInstructionKind.Branch,
                ((int)(word & 0x03FF_FFFC) << 6) >> 6),
            19 => DecodeIndirect(shape, data, basis),
            31 => DecodeIndexed(shape, data, basis),
            >= 32 and <= 45 or >= 48 and <= 55 => DecodeD(shape, opcode, data, basis, immediate),
            58 or 62 => DecodeDs(shape, opcode, data, basis),
            _ => shape
        };
    }

    private static PpuInstruction Branch(
        PpuInstruction shape, PpuInstructionKind kind, int displacement, int options = -1, int condition = -1) =>
        shape with
        {
            Kind = kind,
            Displacement = displacement,
            BranchOptions = options,
            ConditionBit = condition,
            Absolute = kind is PpuInstructionKind.Branch or PpuInstructionKind.BranchConditional &&
                       (shape.Word & 2) != 0,
            Link = (shape.Word & 1) != 0
        };

    private static PpuInstruction DecodeIndirect(PpuInstruction shape, int options, int condition)
    {
        if ((shape.Word & 0xE000) != 0)
        {
            return shape;
        }

        return ((shape.Word >> 1) & 0x3FF) switch
        {
            16 => Branch(shape, PpuInstructionKind.BranchLinkRegister, 0, options, condition),
            528 when (options & 4) != 0 => Branch(shape, PpuInstructionKind.BranchCountRegister, 0, options, condition),
            _ => shape
        };
    }

    private static PpuInstruction DecodeD(PpuInstruction shape, uint opcode, int data, int basis, int displacement)
    {
        var width = opcode switch
        {
            34 or 35 or 38 or 39 => 1,
            >= 40 and <= 45 => 2,
            50 or 51 or 54 or 55 => 8,
            _ => 4
        };
        var store = opcode is 36 or 37 or 38 or 39 or 44 or 45 or >= 52;
        return Storage(shape, data, basis, -1, displacement, width, store, (opcode & 1) != 0, opcode >= 48);
    }

    private static PpuInstruction DecodeDs(PpuInstruction shape, uint opcode, int data, int basis)
    {
        var sub = shape.Word & 3;
        if (sub == 3 || (opcode == 62 && sub == 2))
        {
            return shape;
        }

        return Storage(shape, data, basis, -1, unchecked((short)(shape.Word & 0xFFFC)),
            sub == 2 ? 4 : 8, opcode == 62, sub == 1, false);
    }

    private static PpuInstruction DecodeIndexed(PpuInstruction shape, int data, int basis)
    {
        if ((shape.Word & 1) != 0)
        {
            return shape;
        }

        var index = (int)((shape.Word >> 11) & 31);
        var opcode = (shape.Word >> 1) & 0x3FF;
        // X-form loads and stores (Book I 3.3.2-3.3.5, 4.6.2-4.6.3): the indexed
        // forms, their update forms (u: rA = EA) and the byte-reversed forms.
        var (width, store, floating, update, reversed) = opcode switch
        {
            21 => (8, false, false, false, false),
            53 => (8, false, false, true, false),
            23 or 341 => (4, false, false, false, false),
            55 or 373 => (4, false, false, true, false),
            87 => (1, false, false, false, false),
            119 => (1, false, false, true, false),
            279 or 343 => (2, false, false, false, false),
            311 or 375 => (2, false, false, true, false),
            149 => (8, true, false, false, false),
            181 => (8, true, false, true, false),
            151 => (4, true, false, false, false),
            183 => (4, true, false, true, false),
            215 => (1, true, false, false, false),
            247 => (1, true, false, true, false),
            407 => (2, true, false, false, false),
            439 => (2, true, false, true, false),
            532 => (8, false, false, false, true),
            534 => (4, false, false, false, true),
            790 => (2, false, false, false, true),
            660 => (8, true, false, false, true),
            662 => (4, true, false, false, true),
            918 => (2, true, false, false, true),
            535 => (4, false, true, false, false),
            567 => (4, false, true, true, false),
            599 => (8, false, true, false, false),
            631 => (8, false, true, true, false),
            663 => (4, true, true, false, false),
            695 => (4, true, true, true, false),
            727 => (8, true, true, false, false),
            759 => (8, true, true, true, false),
            _ => (0, false, false, false, false)
        };

        return width == 0 ? shape : Storage(shape, data, basis, index, 0, width, store, update, floating) is { Kind: not PpuInstructionKind.Unknown } decoded
            ? decoded with { ByteReversed = reversed }
            : shape;
    }

    private static PpuInstruction Storage(
        PpuInstruction shape, int data, int basis, int index, int displacement,
        int width, bool store, bool update, bool floating)
    {
        if (update && (basis == 0 || (!store && !floating && basis == data)))
        {
            return shape;
        }

        return shape with
        {
            Kind = store ? PpuInstructionKind.Store : PpuInstructionKind.Load,
            DataRegister = data,
            BaseRegister = basis,
            IndexRegister = index,
            Displacement = displacement,
            AccessWidth = width,
            Update = update,
            FloatingPoint = floating
        };
    }
}
