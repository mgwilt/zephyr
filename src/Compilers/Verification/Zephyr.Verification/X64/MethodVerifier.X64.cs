using System;
using System.Collections.Immutable;
using System.IO;
using Microsoft.Z3;
using Op = Zephyr.Verification.X64Operation;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // Slots 0..15 are hardware registers in the encoding's order. Slots 16..31
    // model [rsp-8] through [rsp-128]. The last two are incoming stack args.
    private static readonly NativeLayout s_x64 = new(34, [7, 6, 2, 1, 8, 9, 32, 33],
        [7, 6, 10, 11, 8, 9, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26], SecondResult: 2);

    internal void VerifyX64(ImmutableArray<byte> bytes)
    {
        _paths = 0;
        _prover.Layer = "x64";
        X64Instruction[] code;
        try
        {
            code = X64Instruction.Decode(bytes.AsSpan(), allowLoop: _sourceLoops.Count != 0 || HasBulkLoop);
        }
        catch (InvalidDataException error)
        {
            throw NativeFailure(error.Message);
        }

        int arguments = NativeValues(_entry, null).Count;
        var controls = new NativeControl[code.Length];
        for (int i = 0; i < controls.Length; i++)
        {
            X64Instruction op = code[i];
            if (op is { Operation: Op.ReadSlot, Displacement: > 0 } && 6 + op.Displacement / 8 > arguments)
            {
                throw NativeFailure($"No incoming stack argument at byte offset {op.Offset}.");
            }

            controls[i] = op.Operation switch
            {
                Op.Return => new(op.Offset, Returns: true),
                Op.Branch => new(op.Offset, Target: op.Target),
                Op.BranchIf => new(op.Offset, Target: op.Target, Condition: op.Condition),
                Op.Compare => new(op.Offset, WrittenSlot: NoWrite, Inputs: Slot(0) | Slot(1)),
                Op.Store => new(op.Offset, WrittenSlot: NoWrite, Inputs: Slot(0) | Slot(1) | Slot(2)),
                Op.Move => new(op.Offset, WrittenSlot: op.Destination, Inputs: Slot(op.Source)),
                Op.ReadSlot => new(op.Offset, WrittenSlot: op.Destination, Inputs: Slot(StackSlot(op))),
                Op.Immediate => new(op.Offset, WrittenSlot: op.Destination),
                Op.WriteSlot => new(op.Offset, WrittenSlot: StackSlot(op), Inputs: Slot(op.Destination)),
                Op.Load => new(op.Offset, WrittenSlot: 0, Inputs: Slot(1) | Slot(2)),
                Op.Extend => new(op.Offset, WrittenSlot: 0, Inputs: Slot(0)),
                Op.Add or Op.Subtract or Op.Or or Op.LeftShift or Op.RightShift or Op.Select =>
                    new(op.Offset, WrittenSlot: 0, Inputs: Slot(0) | Slot(1)),
                _ => new(op.Offset)
            };
        }

        VerifyNative(controls, s_x64, (machine, pc) => ExecuteX64(machine, code[pc]), TestX64);
    }

    private static int StackSlot(X64Instruction op) => RegisterAnalysis.X64Slot(op.Displacement);

    private void ExecuteX64(Machine machine, X64Instruction op)
    {
        BitVecExpr[] registers = machine.Registers;
        uint width = op.Width;
        BitVecExpr Read(int register) => _numbers.Resize(registers[register], false, width);
        void Write(int register, BitVecExpr value) => registers[register] = _numbers.Resize(value, false, 64);

        switch (op.Operation)
        {
            case Op.Move:
                Write(op.Destination, Read(op.Source));
                return;
            case Op.Immediate:
                Write(op.Destination, Z.MkBV(op.Constant, width));
                return;
            case Op.ReadSlot:
                Write(op.Destination, Read(StackSlot(op)));
                return;
            case Op.WriteSlot:
                registers[StackSlot(op)] = registers[op.Destination];
                return;
            case Op.Load or Op.Store:
                machine.HasScalarAccess = true;
                ExecuteX64Access(machine, op);
                return;
            case Op.FindByte:
                ExecuteByteSearch(machine, s_x64, op.Offset);
                return;
            case Op.SumWords or Op.CountBytes:
                byte? marker = op.Operation == Op.CountBytes ? (byte)op.Constant : null;
                registers[2] = ExecuteReduction(machine, s_x64, op.Signed, marker);
                registers[0] = marker.HasValue ? Z.MkBV(op.Constant, 64) : Z.MkZeroExt(32, machine.Reduced!.Start);
                return;
            case Op.Broadcast:
                Write(0, Z.MkBV(op.Constant, 32));
                BroadcastByte(machine, (byte)op.Constant);
                return;
            case Op.LoadVector or Op.StoreVector:
                RecordVectorAccess(machine, op.Operation == Op.StoreVector, registers[2], registers[1]);
                return;
            case Op.Reverse:
                Write(0, ReverseBytes(Read(0)));
                return;
            case Op.SwapLowBytes:
                registers[0] = Z.MkConcat(Z.MkExtract(63, 16, registers[0]), ReverseBytes(Z.MkExtract(15, 0, registers[0])));
                return;
            case Op.Extend:
                Write(0, _numbers.Resize(Z.MkExtract(op.ElementWidth - 1, 0, registers[0]), op.Signed, width));
                return;
            case Op.Compare:
                machine.Comparison = (Read(0), Read(1));
                return;
            case Op.Set:
                // SETcc writes AL only. In particular it does not zero AH.
                var low = (BitVecExpr)Z.MkITE(TestX64(machine, op.Condition), Z.MkBV(1, 8), Z.MkBV(0, 8));
                registers[0] = Z.MkConcat(Z.MkExtract(63, 8, registers[0]), low);
                return;
            case Op.Select:
                Write(0, SearchPosition(machine, (BitVecExpr)Z.MkITE(TestX64(machine, op.Condition), Read(1), Read(0)),
                    Read(0), uint.MaxValue));
                return;
            case Op.SignHigh:
                Write(2, SignHigh(Read(0)));
                return;
            case Op.InvertRight:
                Write(1, Z.MkBVNot(Read(1)));
                return;
        }

        // A fresh comparison is required after anything that may alter flags.
        machine.Comparison = null;
        if (op.Operation == Op.ClearHigh)
        {
            registers[2] = Z.MkBV(0, 64);
            return;
        }

        BitVecExpr left = Read(0);
        BitVecExpr right = Read(1);
        if (op.Operation == Op.Divide)
        {
            CheckX64Division(machine.State, op, left, right, Read(2));
            Write(0, op.Signed ? Z.MkBVSDiv(left, right) : Z.MkBVUDiv(left, right));
            Write(2, op.Signed ? Z.MkBVSRem(left, right) : Z.MkBVURem(left, right));
            return;
        }

        BitVecExpr Count() => Z.MkBVAND(right, Z.MkBV(width - 1, width));
        Write(0, op.Operation switch
        {
            Op.Add => Z.MkBVAdd(left, right),
            Op.Subtract => SearchPosition(machine, Z.MkBVSub(left, right), right, 1),
            Op.Multiply => Z.MkBVMul(left, right),
            Op.And => Z.MkBVAND(left, right),
            Op.Or => Z.MkBVOR(left, right),
            Op.Xor => Z.MkBVXOR(left, right),
            Op.LeftShift => Z.MkBVSHL(left, Count()),
            Op.RightShift when op.Signed => Z.MkBVASHR(left, Count()),
            Op.RightShift => Z.MkBVLSHR(left, Count()),
            _ => throw NativeFailure("Unexpected x64 instruction.")
        });
    }

    private BitVecExpr SignHigh(BitVecExpr low) =>
        Z.MkBVASHR(low, Z.MkBV(low.SortSize - 1, low.SortSize));

    private void CheckX64Division(State state, X64Instruction op, BitVecExpr left, BitVecExpr right, BitVecExpr high)
    {
        // DIV and IDIV use the double-width dividend in (r/e)dx:(r/e)ax.
        // A single-width expression is valid only after proving the upper
        // half, absence of division by zero and representability of quotient.
        uint width = op.Width;
        BitVecExpr zero = Z.MkBV(0, width);
        BoolExpr overflow = op.Signed
            ? Z.MkAnd(Z.MkEq(left, Z.MkBV(1UL << (int)(width - 1), width)), Z.MkEq(right, Z.MkBV(-1, width)))
            : Z.MkFalse();
        _prover.Prove(state, Z.MkAnd(Z.MkEq(high, op.Signed ? SignHigh(left) : zero),
            Z.MkNot(Z.MkEq(right, zero)), Z.MkNot(overflow)), "ZPH5002",
            $"Division at byte offset {op.Offset} can trap or consume an incorrect dividend.", _method.Location);
    }

    private BoolExpr TestX64(Machine machine, int condition)
    {
        (BitVecExpr a, BitVecExpr b) = machine.Comparison ?? throw NativeFailure("Expected a live x64 comparison.");
        return condition switch
        {
            2 => Z.MkBVULT(a, b),
            3 => Z.MkBVUGE(a, b),
            4 => Z.MkEq(a, b),
            5 => Z.MkNot(Z.MkEq(a, b)),
            6 => Z.MkBVULE(a, b),
            7 => Z.MkBVUGT(a, b),
            12 => Z.MkBVSLT(a, b),
            13 => Z.MkBVSGE(a, b),
            14 => Z.MkBVSLE(a, b),
            15 => Z.MkBVSGT(a, b),
            _ => throw NativeFailure("Unsupported x64 condition code.")
        };
    }

    private void ExecuteX64Access(Machine machine, X64Instruction op)
    {
        BitVecExpr[] registers = machine.Registers;
        BitVecExpr pointer = registers[2];
        BitVecExpr index = registers[1];
        bool store = op.Operation == Op.Store;
        foreach ((BufferView view, bool writable) in _nativeBuffers.Values)
        {
            if (view.Element.Width != (op.ByteIndex ? 8u : op.ElementWidth) || store && !writable ||
                !pointer.Equals(ByteAddress(view, view.Address)))
            {
                continue;
            }

            // The scaled address uses all 64 bits of rcx, unlike the managed
            // index. Prove zero extension before using its low half.
            BitVecExpr offset = _numbers.Resize(index, false, 32);
            _prover.Prove(machine.State, Z.MkEq(index, Z.MkZeroExt(32, offset)), "ZPH5002",
                $"The x64 index at byte offset {op.Offset} can have nonzero high bits.", _method.Location);
            BitVecExpr displacement = op.ByteIndex ? index : Z.MkBVMul(index, Z.MkBV(op.ElementWidth / 8, 64));
            BitVecExpr? loaded = NativeAccess(machine, view, pointer, displacement, offset,
                op.Offset, store, op.Signed, registers[0], op.ElementWidth);
            if (loaded != null)
            {
                registers[0] = loaded;
            }

            return;
        }

        throw NativeFailure($"Expected a matching span pointer and access permissions at byte offset {op.Offset}.");
    }
}
