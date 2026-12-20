using System.Collections.Immutable;
using System.IO;
using Microsoft.Z3;
using static Zephyr.Verification.Arm64Operation;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private static readonly NativeLayout s_arm64 = new(18, [0, 1, 2, 3, 4, 5, 6, 7],
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16], SecondResult: 1);

    // AAPCS64 leaf entry. Model all unused register bits as arbitrary, including
    // the upper bits of narrow arguments. No initial flags are assumed. Only the
    // exact RET X30 encoding can terminate a path.
    internal void VerifyArm64(ImmutableArray<uint> words)
    {
        _paths = 0;
        _prover.Layer = "arm64";
        Arm64Instruction[] instructions;
        try
        {
            instructions = Arm64Instruction.DecodeBody(words.AsSpan(), allowLoop: _sourceLoops.Count != 0 || HasBulkLoop);
        }
        catch (InvalidDataException error)
        {
            throw NativeFailure(error.Message);
        }

        var controls = new NativeControl[instructions.Length];
        for (int i = 0; i < controls.Length; i++)
        {
            Arm64Instruction op = instructions[i];
            controls[i] = op.Operation switch
            {
                Return => new(i * 4, Returns: true),
                Branch => new(i * 4, Target: i + op.Displacement),
                BranchConditional => new(i * 4, Target: i + op.Displacement, Condition: op.Test),
                Compare => new(i * 4, WrittenSlot: NoWrite, Inputs: Slot(op.Left) | Slot(op.Right)),
                CompareImmediate => new(i * 4, WrittenSlot: NoWrite, Inputs: Slot(op.Left)),
                Store => new(i * 4, WrittenSlot: NoWrite, Inputs: Slot(op.Left) | Slot(op.Right) | Slot(op.Destination)),
                Load or LoadSigned or Add or Subtract or Or or ShiftLeft or ShiftRightLogical or Select =>
                    new(i * 4, WrittenSlot: op.Destination == 31 ? NoWrite : op.Destination, Inputs: Slot(op.Left) | Slot(op.Right)),
                ZeroExtend => new(i * 4, WrittenSlot: op.Destination == 31 ? NoWrite : op.Destination, Inputs: Slot(op.Left)),
                MoveKeep => new(i * 4, WrittenSlot: op.Destination == 31 ? NoWrite : op.Destination, Inputs: Slot(op.Destination)),
                AddImmediate or SubtractImmediate => new(i * 4, WrittenSlot: op.Destination, Inputs: Slot(op.Left)),
                MoveZero => new(i * 4, WrittenSlot: op.Destination == 31 ? NoWrite : op.Destination),
                _ => new(i * 4)
            };
        }

        VerifyNative(controls, s_arm64, (machine, pc) => ExecuteArm64(machine, instructions[pc]), Test);
    }

    private void ExecuteArm64Access(Machine machine, Arm64Instruction instruction)
    {
        if (!_nativeBuffers.TryGetValue(instruction.Left, out var parameter) ||
            parameter.View.Element.Width != (instruction.ByteIndex ? 8u : instruction.ElementWidth) ||
            instruction.Operation == Store && !parameter.Writable)
        {
            throw NativeFailure("Memory access requires a span base register, matching width and compatible permissions.");
        }

        BitVecExpr Register(int index) => index == 31 ? Z.MkBV(0, 64) : machine.Registers[index];
        BufferView view = parameter.View;
        BitVecExpr offset = _numbers.Resize(Register(instruction.Right), false, 32);
        // UXTW uses only the low 32 bits. S selects the scale.
        BitVecExpr displacement = Z.MkBVSHL(Z.MkZeroExt(32, offset),
            Z.MkBV(instruction.ByteIndex ? 0u : instruction.Bits >> 30, 64));
        BitVecExpr? loaded = NativeAccess(machine, view, Register(instruction.Left),
            displacement, offset, (machine.Pc - 1) * 4, instruction.Operation == Store, instruction.Operation == LoadSigned,
            Register(instruction.Destination), instruction.ElementWidth);
        if (loaded != null && instruction.Destination != 31)
        {
            machine.Registers[instruction.Destination] = loaded;
        }
    }

    private void ExecuteArm64(Machine machine, Arm64Instruction instruction)
    {
        if (instruction.Operation is Load or LoadSigned or Store)
        {
            machine.HasScalarAccess = true;
            ExecuteArm64Access(machine, instruction);
            return;
        }

        if (instruction.Operation == FindByte)
        {
            ExecuteByteSearch(machine, s_arm64, (machine.Pc - 1) * 4);
            machine.Pc += instruction.Words - 1;
            return;
        }

        if (instruction.Operation is SumSigned or SumUnsigned or CountBytes)
        {
            byte? marker = instruction.Operation == CountBytes ? instruction.RepeatedByte : null;
            machine.Registers[6] = ExecuteReduction(machine, s_arm64, instruction.Operation == SumSigned, marker);
            machine.Pc += instruction.Words - 1;
            return;
        }

        if (instruction.Operation == Broadcast)
        {
            BroadcastByte(machine, instruction.RepeatedByte);
            return;
        }

        if (instruction.Operation is LoadVector or StoreVector)
        {
            BitVecExpr index = instruction.Right == 31 ? Z.MkBV(0, 64) : machine.Registers[instruction.Right];
            RecordVectorAccess(machine, instruction.Operation == StoreVector, machine.Registers[instruction.Left],
                Z.MkZeroExt(32, Z.MkExtract(31, 0, index)));
            return;
        }

        uint width = instruction.Width;
        BitVecExpr ReadRegister(int index) =>
            index == 31 ? Z.MkBV(0, width) : _numbers.Resize(machine.Registers[index], false, width);
        BitVecExpr Immediate() => Z.MkBV(instruction.Immediate << (int)instruction.HalfOffset, width);
        BitVecExpr Keep()
        {
            BitVecExpr original = ReadRegister(instruction.Destination);
            BitVecExpr mask = Z.MkBV(~(0xFFFFUL << (int)instruction.HalfOffset), width);
            return Z.MkBVOR(Z.MkBVAND(original, mask), Immediate());
        }

        BitVecExpr left = instruction.Operation is MoveKeep or MoveZero ? Z.MkBV(0, width) : ReadRegister(instruction.Left);
        BitVecExpr right = instruction.Operation switch
        {
            MoveKeep or MoveZero or SignExtend or ZeroExtend or Reverse or ReverseHalfWords => Z.MkBV(0, width),
            AddImmediate or SubtractImmediate or CompareImmediate => Z.MkBV(instruction.SmallImmediate, width),
            _ => ReadRegister(instruction.Right)
        };
        if (instruction.Operation is Compare or CompareImmediate)
        {
            machine.Comparison = (left, right);
            return;
        }

        BitVecExpr Shift() => Z.MkBVAND(right, Z.MkBV(width - 1, width));
        BitVecExpr Divide(bool signed) => (BitVecExpr)Z.MkITE(Z.MkEq(right, Z.MkBV(0, width)), Z.MkBV(0, width),
            signed ? Z.MkBVSDiv(left, right) : Z.MkBVUDiv(left, right));

        BitVecExpr value = instruction.Operation switch
        {
            MoveZero => Immediate(),
            MoveKeep => Keep(),
            Reverse => ReverseBytes(left),
            ReverseHalfWords => Z.MkConcat(ReverseBytes(Z.MkExtract(31, 16, left)), ReverseBytes(Z.MkExtract(15, 0, left))),
            SignExtend or ZeroExtend => _numbers.Resize(Z.MkExtract(instruction.HighestBit, 0, left),
                instruction.Operation == SignExtend, width),
            Add or AddImmediate => Z.MkBVAdd(left, right),
            Subtract or SubtractImmediate => SearchPosition(machine, Z.MkBVSub(left, right), right, 1),
            Multiply => Z.MkBVMul(left, right),
            And => Z.MkBVAND(left, right),
            Or => Z.MkBVOR(left, right),
            OrNot => Z.MkBVOR(left, Z.MkBVNot(right)),
            Xor => Z.MkBVXOR(left, right),
            SignedDivide => Divide(true),
            UnsignedDivide => Divide(false),
            ShiftLeft => Z.MkBVSHL(left, Shift()),
            ShiftRightArithmetic => Z.MkBVASHR(left, Shift()),
            ShiftRightLogical => Z.MkBVLSHR(left, Shift()),
            Set => (BitVecExpr)Z.MkITE(Test(machine, instruction.Test), Z.MkBV(0, 32), Z.MkBV(1, 32)),
            Select => SearchPosition(machine, (BitVecExpr)Z.MkITE(Test(machine, instruction.Test), left, right), right, uint.MaxValue),
            _ => throw NativeFailure("Unexpected register instruction.")
        };

        if (instruction.Destination != 31)
        {
            machine.Registers[instruction.Destination] = _numbers.Resize(value, false, 64);
        }
    }

    private BoolExpr Test(Machine machine, int condition)
    {
        (BitVecExpr a, BitVecExpr b) = machine.Comparison ?? throw NativeFailure("Condition flags read before compare.");
        return condition switch
        {
            0 => Z.MkEq(a, b),
            1 => Z.MkNot(Z.MkEq(a, b)),
            2 => Z.MkBVUGE(a, b),
            3 => Z.MkBVULT(a, b),
            8 => Z.MkBVUGT(a, b),
            9 => Z.MkBVULE(a, b),
            10 => Z.MkBVSGE(a, b),
            11 => Z.MkBVSLT(a, b),
            12 => Z.MkBVSGT(a, b),
            13 => Z.MkBVSLE(a, b),
            _ => throw NativeFailure("Unsupported condition flags.")
        };
    }
}
