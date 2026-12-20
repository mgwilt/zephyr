using System.IO;

namespace Zephyr.Verification;

// This decoder intentionally shares no opcode table or instruction nodes with
// the emitter. Only the little-endian instruction words cross the boundary.
internal enum Arm64Operation
{
    Return,
    Branch,
    BranchConditional,
    Set,
    Select,
    Compare,
    CompareImmediate,
    MoveZero,
    MoveKeep,
    SignExtend,
    ZeroExtend,
    ReverseHalfWords,
    Reverse,
    Load,
    LoadSigned,
    Store,
    LoadVector,
    StoreVector,
    Broadcast,
    SumSigned,
    SumUnsigned,
    CountBytes,
    FindByte,
    Interior,
    Add,
    AddImmediate,
    Subtract,
    SubtractImmediate,
    Multiply,
    SignedDivide,
    UnsignedDivide,
    And,
    Or,
    OrNot,
    Xor,
    ShiftLeft,
    ShiftRightLogical,
    ShiftRightArithmetic
}

internal readonly partial record struct Arm64Instruction(Arm64Operation Operation, uint Bits)
{
    public uint Width => Bits >> 31 == 0 ? 32u : 64u;
    public uint ElementWidth => 8u << (int)(Bits >> 30);
    public bool ByteIndex => ElementWidth > 8 && (Bits & 0x1000) == 0;
    public int Destination => (int)(Bits & 31);
    public int Left => (int)((Bits >> 5) & 31);
    public int Right => (int)((Bits >> 16) & 31);
    public uint HalfOffset => ((Bits >> 21) & 3) * 16;
    public ulong Immediate => (Bits >> 5) & 0xFFFF;
    public uint SmallImmediate => (Bits >> 10) & 4095;
    public byte RepeatedByte => (byte)((Bits >> 11 & 224) | (Bits >> 5 & 31));
    public uint HighestBit => (Bits >> 10) & 63;
    public int Test => (int)(Operation == Arm64Operation.BranchConditional ? Bits & 15 : (Bits >> 12) & 15);
    public int Displacement => DecoderRules.Arm64Displacement(Bits, Operation == Arm64Operation.BranchConditional);

    public static Arm64Instruction Decode(uint bits, int pc, int count, bool allowLoop = false)
    {
        Arm64Operation kind = Classify(bits);
        var instruction = new Arm64Instruction(kind, bits);
        if (kind is Arm64Operation.Branch or Arm64Operation.BranchConditional &&
            (instruction.Displacement == 0 || (!allowLoop && instruction.Displacement < 0) ||
             DecoderRules.RelativeTarget(pc, instruction.Displacement, count) == -1))
        {
            throw new InvalidDataException("A branch does not target an allowed instruction in this function.");
        }

        if (kind is Arm64Operation.MoveZero or Arm64Operation.MoveKeep && instruction.HalfOffset >= instruction.Width ||
            kind is Arm64Operation.SignExtend or Arm64Operation.ZeroExtend && instruction.HighestBit >= instruction.Width)
        {
            throw new InvalidDataException("An immediate exceeds the instruction width.");
        }

        if (kind is Arm64Operation.BranchConditional or Arm64Operation.Set or Arm64Operation.Select &&
            instruction.Test is not (0 or 1 or 2 or 3 or 8 or 9 or 10 or 11 or 12 or 13))
        {
            throw new InvalidDataException("Unsupported condition code.");
        }

        if (kind is not (Arm64Operation.Branch or Arm64Operation.BranchConditional or Arm64Operation.Return or Arm64Operation.Broadcast))
        {
            bool immediate = kind is Arm64Operation.AddImmediate or Arm64Operation.SubtractImmediate or Arm64Operation.CompareImmediate;
            bool memory = kind is Arm64Operation.Load or Arm64Operation.LoadSigned or Arm64Operation.Store or
                Arm64Operation.LoadVector or Arm64Operation.StoreVector;
            if ((memory || immediate) && instruction.Left == 31 ||
                kind is Arm64Operation.AddImmediate or Arm64Operation.SubtractImmediate && instruction.Destination == 31)
            {
                throw new InvalidDataException("An instruction cannot use the stack pointer.");
            }

            CheckRegister(instruction.Destination);
            if (kind is not (Arm64Operation.MoveZero or Arm64Operation.MoveKeep))
            {
                CheckRegister(instruction.Left);
                if (!immediate && kind is not (Arm64Operation.SignExtend or Arm64Operation.ZeroExtend or
                    Arm64Operation.Reverse or Arm64Operation.ReverseHalfWords))
                {
                    CheckRegister(instruction.Right);
                }
            }
        }

        return instruction;

        static void CheckRegister(int register)
        {
            if (register is > 17 and < 31)
            {
                throw new InvalidDataException("Only volatile registers x0 through x17 and the zero register are admitted.");
            }
        }
    }

    private static Arm64Operation Classify(uint bits)
    {
        if (bits == 0xD65F03C0)
        {
            return Arm64Operation.Return;
        }

        if ((bits & 0xFC000000) == 0x14000000)
        {
            return Arm64Operation.Branch;
        }

        if ((bits & 0xFF000010) == 0x54000000)
        {
            return Arm64Operation.BranchConditional;
        }

        if ((bits & 0xFFFF0FE0) == 0x1A9F07E0)
        {
            return Arm64Operation.Set;
        }

        if ((bits & 0x7FE00C00) == 0x1A800000)
        {
            return Arm64Operation.Select;
        }

        if ((bits & 0x7FE0FC1F) == 0x6B00001F)
        {
            return Arm64Operation.Compare;
        }

        // Unshifted twelve-bit immediates. Register 31 in Rn or Rd means
        // SP for ADD/SUB, never the zero register accepted by the other form.
        if ((bits & 0x7FC0001F) == 0x7100001F)
        {
            return Arm64Operation.CompareImmediate;
        }

        if ((bits & 0x7FC00000) is 0x11000000 or 0x51000000)
        {
            return (bits & 0x40000000) == 0 ? Arm64Operation.AddImmediate : Arm64Operation.SubtractImmediate;
        }

        if ((bits & 0x7F800000) is 0x52800000 or 0x72800000)
        {
            return (bits & 0x20000000) == 0 ? Arm64Operation.MoveZero : Arm64Operation.MoveKeep;
        }

        if ((bits & 0xFFFF0000) is 0x13000000 or 0x53000000 or 0x93400000 or 0xD3400000)
        {
            return (bits & 0x40000000) == 0 ? Arm64Operation.SignExtend : Arm64Operation.ZeroExtend;
        }

        switch (bits & 0xFFFFFC00)
        {
            case 0x5AC00400:
                return Arm64Operation.ReverseHalfWords;
            case 0x5AC00800 or 0xDAC00C00:
                return Arm64Operation.Reverse;
        }

        // Only MOVI V0.16B, #imm8. The literal occupies abc:defgh.
        if ((bits & 0xFFF8FC1F) == 0x4F00E400)
        {
            return Arm64Operation.Broadcast;
        }

        // Only Q0, register-offset UXTW and a scale of one byte.
        switch (bits & 0xFFE0FC1F)
        {
            case 0x3CE04800: return Arm64Operation.LoadVector;
            case 0x3CA04800: return Arm64Operation.StoreVector;
        }

        switch (bits & 0xFFE0FC00)
        {
            case 0x38604800 or 0x78605800 or 0xB8605800 or 0xF8605800:
            case 0x78604800 or 0xB8604800 or 0xF8604800:
                return Arm64Operation.Load;
            case 0x38E04800 or 0x78E05800:
                return Arm64Operation.LoadSigned;
            case 0x38204800 or 0x78205800 or 0xB8205800 or 0xF8205800:
            case 0x78204800 or 0xB8204800 or 0xF8204800:
                return Arm64Operation.Store;
        }

        return (bits & 0x7FE0FC00) switch
        {
            0x0B000000 => Arm64Operation.Add,
            0x4B000000 => Arm64Operation.Subtract,
            0x1B007C00 => Arm64Operation.Multiply,
            0x1AC00C00 => Arm64Operation.SignedDivide,
            0x1AC00800 => Arm64Operation.UnsignedDivide,
            0x0A000000 => Arm64Operation.And,
            0x2A000000 => Arm64Operation.Or,
            0x2A200000 => Arm64Operation.OrNot,
            0x4A000000 => Arm64Operation.Xor,
            0x1AC02000 => Arm64Operation.ShiftLeft,
            0x1AC02400 => Arm64Operation.ShiftRightLogical,
            0x1AC02800 => Arm64Operation.ShiftRightArithmetic,
            _ => throw new InvalidDataException($"Unknown or forbidden instruction 0x{bits:x8}.")
        };
    }
}
