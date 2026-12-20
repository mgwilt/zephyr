using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Zephyr.Native;
using Zephyr.Native.Arm64;
using Zephyr.Native.X64;
using static Zephyr.Native.X64.Register;
using static Zephyr.Verification.Arm64Operation;
using Assembler = Zephyr.Native.X64.Assembler;
using Condition = Zephyr.Native.X64.Condition;

namespace Zephyr.Verification;

/// <summary>
/// Reuse the optimized fixed-width register program as instruction selection
/// input. Only the separately decoded x64 bytes enter x64 verification.
/// </summary>
internal sealed class X64Lowerer
{
    private static ReadOnlySpan<Register> Registers => [Rdi, Rsi, R10, R11, R8, R9];
    private readonly Assembler _code = new();
    private readonly HashSet<int> _targets = [];
    private readonly Arm64Instruction[] _operations;
    private readonly MethodContract _method;

    private X64Lowerer(Arm64Function program, MethodContract method)
    {
        _method = method;
        _operations = Arm64Instruction.DecodeBody(program.Words.AsSpan(), allowLoop: true);
        for (int i = 0; i < _operations.Length; i++)
        {
            Arm64Instruction op = _operations[i];
            if (op.Operation is Branch or BranchConditional)
            {
                _targets.Add(i + op.Displacement);
            }
        }
    }

    public static NativeFunction Compile(Arm64Function program, MethodContract method)
    {
        try
        {
            var lowerer = new X64Lowerer(program, method);
            lowerer.Emit();
            return new NativeFunction(program.Symbol, program.Prototype, lowerer._code.Finish());
        }
        catch (InvalidDataException error)
        {
            throw new VerificationFailure("ZPH5001", error.Message, method.Location);
        }
    }

    private void Emit()
    {
        // Preserve the third and fourth incoming arguments. The lowering
        // reserves rax, rcx and rdx for shifts, division and memory operands.
        int inputs = _method.Symbol.Parameters.Sum(p => NativeTupleLayout.ArgumentSlots(CilImage.ParameterType(p.Type)!.Value));
        bool pair = CilImage.ParameterType(_method.Symbol.ReturnType) is { IsTuple: true } result &&
            new NativeTupleLayout(result.Fields).Size > 8;
        if (inputs > 2)
        {
            _code.Move(true, R10, Rdx);
        }

        if (inputs > 3)
        {
            _code.Move(true, R11, Rcx);
        }

        for (int i = 6; i < inputs; i++)
        {
            _code.Stack(false, Rax, 8 * (i - 5));
            Write(i);
        }

        for (int i = 0; i < _operations.Length; i++)
        {
            if (_targets.Contains(i))
            {
                _code.Label(i);
            }
            Arm64Instruction op = _operations[i];
            bool wide = op.Width == 64;
            switch (op.Operation)
            {
                case Return:
                    if (!_method.Symbol.ReturnsVoid)
                    {
                        Read(0, Rax, true);
                    }

                    if (pair)
                    {
                        Read(1, Rdx, true);
                    }

                    _code.Return(!_method.Symbol.ReturnsVoid, pair);
                    break;
                case Branch:
                    _code.Branch(i + op.Displacement);
                    break;
                case BranchConditional:
                    _code.Branch(i + op.Displacement, Map(op.Test));
                    break;
                case MoveZero:
                    ulong constant = op.Immediate << (int)op.HalfOffset;
                    while (i + 1 < _operations.Length && !_targets.Contains(i + 1) &&
                        _operations[i + 1] is { Operation: MoveKeep } next &&
                        next.Width == op.Width && next.Destination == op.Destination)
                    {
                        constant = constant & ~(0xffffUL << (int)next.HalfOffset) | next.Immediate << (int)next.HalfOffset;
                        i++;
                    }

                    if (op.Destination < Registers.Length)
                    {
                        _code.Immediate(wide, Registers[op.Destination], constant);
                    }
                    else
                    {
                        _code.Immediate(wide, Rax, constant);
                        Write(op.Destination);
                    }

                    break;
                case MoveKeep:
                    Read(op.Destination, Rax, wide);
                    _code.Immediate(wide, Rcx, ~(0xffffUL << (int)op.HalfOffset));
                    _code.And(wide);
                    _code.Immediate(wide, Rcx, op.Immediate << (int)op.HalfOffset);
                    _code.Or(wide);
                    Write(op.Destination);
                    break;
                case Reverse or ReverseHalfWords:
                    // Only the low halfword is consumed by a 16-bit store
                    // or by the following sign/zero extension.
                    Read(op.Left, Rax, wide);
                    _code.Reverse(op.Operation == ReverseHalfWords ? 16u : op.Width);
                    Write(op.Destination);
                    break;
                case SignExtend or ZeroExtend:
                    Read(op.Left, Rax, false);
                    _code.Extend(wide, op.HighestBit + 1, op.Operation == SignExtend);
                    Write(op.Destination);
                    break;
                case Set:
                    _code.Set(Map(op.Test ^ 1));
                    Write(op.Destination);
                    break;
                case Select:
                    Read(op.Right, Rax, wide);
                    Read(op.Left, Rcx, wide);
                    _code.Select(wide, Map(op.Test));
                    Write(op.Destination);
                    break;
                case SumSigned or SumUnsigned or CountBytes or FindByte:
                    _code.Reduce(op.Operation == SumSigned, op.Operation == CountBytes ? op.RepeatedByte : null,
                        search: op.Operation == FindByte);
                    i += op.Words - 1;
                    break;
                case Broadcast:
                    _code.Broadcast(op.RepeatedByte);
                    break;
                case LoadVector or StoreVector:
                    Read(op.Left, Rdx, true);
                    Read(op.Right, Rcx, false);
                    _code.VectorAccess(op.Operation == StoreVector);
                    break;
                case Load or LoadSigned or Store:
                    Read(op.Left, Rdx, true);
                    Read(op.Right, Rcx, false);
                    if (op.Operation == Store)
                    {
                        Read(op.Destination, Rax, true);
                    }

                    _code.Access(op.Operation == Store, op.ElementWidth, op.Operation == LoadSigned, op.ByteIndex);
                    if (op.Operation != Store)
                    {
                        Write(op.Destination);
                    }

                    break;
                case Or when op.Left == 31:
                    if (op.Destination < Registers.Length)
                    {
                        Read(op.Right, Registers[op.Destination], wide);
                    }
                    else
                    {
                        Read(op.Right, Rax, wide);
                        Write(op.Destination);
                    }

                    break;
                default:
                    Binary(op, wide);
                    break;
            }
        }
    }

    private void Binary(Arm64Instruction op, bool wide)
    {
        Read(op.Left, Rax, wide);
        if (op.Operation is AddImmediate or SubtractImmediate or CompareImmediate)
        {
            _code.Immediate(false, Rcx, op.SmallImmediate);
        }
        else
        {
            Read(op.Right, Rcx, wide);
        }

        switch (op.Operation)
        {
            case Compare or CompareImmediate: _code.Compare(wide); return;
            case Add or AddImmediate: _code.Add(wide); break;
            case Subtract or SubtractImmediate: _code.Subtract(wide); break;
            case Multiply: _code.Multiply(wide); break;
            case SignedDivide or UnsignedDivide: _code.Divide(wide, op.Operation == SignedDivide); break;
            case And: _code.And(wide); break;
            case Or: _code.Or(wide); break;
            case OrNot:
                _code.ComplementRight(wide);
                _code.Or(wide);
                break;
            case Xor: _code.Xor(wide); break;
            case ShiftLeft or ShiftRightLogical or ShiftRightArithmetic:
                _code.Shift(wide, op.Operation == ShiftLeft, op.Operation == ShiftRightArithmetic);
                break;
            default:
                throw new InvalidDataException("No x64 instruction selection for this operation.");
        }

        Write(op.Destination);
    }

    private void Read(int source, Register destination, bool wide)
    {
        if (source == 31)
        {
            _code.Immediate(false, destination, 0);
        }
        else if (source < Registers.Length)
        {
            _code.Move(wide, destination, Registers[source]);
        }
        else
        {
            _code.Stack(false, destination, Spill(source));
            if (!wide)
            {
                _code.Move(false, destination, destination);
            }
        }
    }

    private void Write(int destination)
    {
        if (destination < Registers.Length)
        {
            _code.Move(true, Registers[destination], Rax);
        }
        else if (destination != 31)
        {
            _code.Stack(true, Rax, Spill(destination));
        }
    }

    private static int Spill(int slot) => -8 * (slot - 5);

    private static Condition Map(int condition) => condition switch
    {
        0 => Condition.Equal,
        1 => Condition.NotEqual,
        2 => Condition.AboveOrEqual,
        3 => Condition.Below,
        8 => Condition.Above,
        9 => Condition.BelowOrEqual,
        10 => Condition.GreaterOrEqual,
        11 => Condition.Less,
        12 => Condition.Greater,
        13 => Condition.LessOrEqual,
        _ => throw new InvalidDataException("No x64 equivalent for this condition.")
    };
}
