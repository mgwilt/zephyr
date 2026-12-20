using System;
using System.Collections.Generic;
using System.IO;
using static Zephyr.Verification.X64Operation;

namespace Zephyr.Verification;

internal enum X64Operation
{
    Return, Branch, BranchIf, Set, Select, Compare,
    Move, Immediate, Extend, SwapLowBytes, Reverse, ReadSlot, WriteSlot, Load, Store, LoadVector, StoreVector, Broadcast,
    SumWords, CountBytes, FindByte,
    Add, Subtract, Multiply, Divide, SignHigh, ClearHigh,
    And, Or, InvertRight, Xor, LeftShift, RightShift
}

/// <summary>
/// Decoder for the admitted x86-64 subset. No emitter nodes, operand tables
/// or label information are used to validate the instruction stream.
/// </summary>
internal readonly partial record struct X64Instruction(
    X64Operation Operation, int Offset, uint Width = 32, int Destination = 0, int Source = 0,
    ulong Constant = 0, int Target = 0, int Condition = 0, uint ElementWidth = 0, bool Signed = false,
    int Displacement = 0, bool ByteIndex = false)
{
    public static X64Instruction[] Decode(ReadOnlySpan<byte> text, bool allowLoop = false)
    {
        var instructions = new List<X64Instruction>();
        var starts = new Dictionary<int, int>();
        var reader = new Reader(text);
        while (reader.Position < text.Length)
        {
            starts.Add(reader.Position, instructions.Count);
            instructions.Add(reader.Read());
        }

        for (int i = 0; i < instructions.Count; i++)
        {
            X64Instruction op = instructions[i];
            if (op.Operation is Branch or BranchIf)
            {
                if (!starts.TryGetValue(op.Target, out int target) || target == i || (target < i && !allowLoop))
                {
                    throw new InvalidDataException($"Invalid branch target at byte offset {op.Offset}.");
                }

                instructions[i] = op with { Target = target };
            }
        }

        return instructions.ToArray();
    }

    private ref partial struct Reader(ReadOnlySpan<byte> code)
    {
        private readonly ReadOnlySpan<byte> _code = code;
        public int Position { get; private set; }

        private byte Take()
        {
            if ((uint)Position >= _code.Length)
            {
                throw new InvalidDataException("Truncated x64 instruction.");
            }

            return _code[Position++];
        }

        private uint ReadUInt32()
        {
            (uint value, int next) = OperandReader.Read32(_code, Position);
            if (next == -1)
            {
                throw new InvalidDataException("Truncated x64 immediate.");
            }

            Position = next;
            return value;
        }

        private ulong ReadUInt64()
        {
            (ulong value, int next) = OperandReader.Read64(_code, Position);
            if (next == -1)
            {
                throw new InvalidDataException("Truncated x64 immediate.");
            }

            Position = next;
            return value;
        }

        private int Target()
        {
            int distance = unchecked((int)ReadUInt32());
            int target = DecoderRules.RelativeTarget(Position, distance, _code.Length);
            if (target == -1)
            {
                throw new InvalidDataException("An x64 branch leaves the current function.");
            }

            return target;
        }

        private static int Register(int index) => index switch
        {
            0 or 1 or 2 or 6 or 7 or 8 or 9 or 10 or 11 => index,
            _ => throw new InvalidDataException("Expected a System V caller-saved integer register.")
        };

        private static int Test(int opcode) => (opcode & 15) switch
        {
            >= 2 and <= 7 or >= 12 => opcode & 15,
            _ => throw new InvalidDataException("Unsupported x64 condition.")
        };

        public X64Instruction Read()
        {
            int start = Position;
            ReadOnlySpan<byte> reduction = [0x44, 0x89, 0xd8, 0x48, 0x8d, 0x14];
            if (_code[start..].StartsWith(reduction))
            {
                Position += reduction.Length;
                return ReadReduction(start);
            }

            byte op = Take();
            if (op == 0xc3)
            {
                return new(Return, start);
            }

            if (op == 0xe9)
            {
                return new(Branch, start, Target: Target());
            }

            if (op == 0xf3)
            {
                // MOVDQU xmm0, [rdx+rcx] or its exact reverse.
                if (Take() != 0x0f || Take() is not (0x6f or 0x7f) || Take() != 0x04 || Take() != 0x0a)
                {
                    throw Invalid(start);
                }

                return new(_code[start + 2] == 0x6f ? LoadVector : StoreVector, start, Width: 128);
            }

            if (op == 0x66)
            {
                if (Take() != 0x89 || Take() != 0x04)
                {
                    throw Invalid(start);
                }

                return Memory(start, Store, 16);
            }

            byte rex = 0;
            if (op is >= 0x40 and <= 0x4f)
            {
                rex = (byte)(op & 15);
                op = Take();
                if (rex == 0 || (rex & 2) != 0)
                {
                    throw Invalid(start);
                }
            }

            uint width = (rex & 8) == 0 ? 32u : 64u;
            int highReg = (rex & 4) << 1;
            int highBase = (rex & 1) << 3;
            if (op is >= 0xb8 and <= 0xbf && highReg == 0)
            {
                int register = Register((op & 7) | highBase);
                if (width == 64)
                {
                    return new(Immediate, start, width, register, Constant: ReadUInt64());
                }

                uint immediate = ReadUInt32();
                // MOV eax, four equal bytes / MOVD xmm0, eax / PSHUFD
                // xmm0, xmm0, 0. Treat the sequence as indivisible so no
                // branch can skip the initializer or select different lanes.
                ReadOnlySpan<byte> splat = [0x66, 0x0f, 0x6e, 0xc0, 0x66, 0x0f, 0x70, 0xc0, 0x00];
                if (register == 0 && _code[Position..].StartsWith(splat))
                {
                    if (immediate != (immediate & 255) * 0x01010101)
                    {
                        throw Invalid(start);
                    }

                    Position += splat.Length;
                    return new(Broadcast, start, Constant: immediate);
                }

                return new(Immediate, start, width, register, Constant: immediate);
            }

            if (op is 0x8b or 0x89 or 0x88)
            {
                byte modRm = Take();
                int reg = Register(((modRm >> 3) & 7) | highReg);
                if (op == 0x89 && (modRm >> 6) == 3)
                {
                    return new(Move, start, width, Register((modRm & 7) | highBase), reg);
                }

                if (modRm == 0x04 && highBase == 0 && highReg == 0 && (op != 0x88 || rex == 0))
                {
                    return Memory(start, op == 0x8b ? Load : Store, op == 0x88 ? 8u : width);
                }

                if ((op == 0x8b || op == 0x89 && width == 64) &&
                    (modRm & 0xc7) == 0x44 && highBase == 0 && Take() == 0x24)
                {
                    int displacement = unchecked((sbyte)Take());
                    if (!DecoderRules.IsStackAccess(displacement, store: op == 0x89))
                    {
                        throw Invalid(start);
                    }

                    return new(op == 0x89 ? WriteSlot : ReadSlot, start, width, reg, Displacement: displacement);
                }

                throw Invalid(start);
            }

            if (highReg != 0 || highBase != 0)
            {
                throw Invalid(start);
            }

            if (op == 0x99)
            {
                return new(SignHigh, start, width);
            }

            if (op == 0x0f)
            {
                return TwoByte(start, width);
            }

            return (op, Take()) switch
            {
                (0x86, 0xc4) when rex == 0 => new(SwapLowBytes, start),
                (0x01, 0xc8) => new(Add, start, width),
                (0x29, 0xc8) => new(Subtract, start, width),
                (0x21, 0xc8) => new(And, start, width),
                (0x09, 0xc8) => new(Or, start, width),
                (0x31, 0xc8) => new(Xor, start, width),
                (0x31, 0xd2) when width == 32 => new(ClearHigh, start),
                (0x39, 0xc8) => new(Compare, start, width),
                (0x63, 0xc0) when width == 64 => new(Extend, start, 64, ElementWidth: 32, Signed: true),
                (0xf7, 0xd1) => new(InvertRight, start, width),
                (0xf7, 0xf1) => new(Divide, start, width),
                (0xf7, 0xf9) => new(Divide, start, width, Signed: true),
                (0xd3, 0xe0) => new(LeftShift, start, width),
                (0xd3, 0xe8) => new(RightShift, start, width),
                (0xd3, 0xf8) => new(RightShift, start, width, Signed: true),
                _ => throw Invalid(start)
            };
        }

        private X64Instruction TwoByte(int start, uint width)
        {
            byte op = Take();
            if (op == 0xc8)
            {
                return new(Reverse, start, width);
            }

            if (op is >= 0x80 and <= 0x8f && width == 32)
            {
                return new(BranchIf, start, Target: Target(), Condition: Test(op));
            }

            byte operand = Take();
            if (op is >= 0x90 and <= 0x9f && width == 32 && operand == 0xc0)
            {
                return new(Set, start, Condition: Test(op));
            }

            if (op is >= 0x40 and <= 0x4f && operand == 0xc1)
            {
                return new(Select, start, width, Condition: Test(op));
            }

            if (op == 0xaf && operand == 0xc1)
            {
                return new(Multiply, start, width);
            }

            if (op is 0xb6 or 0xb7 or 0xbe or 0xbf)
            {
                uint size = (op & 1) == 0 ? 8u : 16u;
                bool signed = (op & 8) != 0;
                if (operand == 0xc0)
                {
                    return new(Extend, start, width, ElementWidth: size, Signed: signed);
                }

                if (operand == 0x04 && width == 32)
                {
                    return Memory(start, Load, size, signed);
                }
            }

            throw Invalid(start);
        }

        private X64Instruction Memory(int start, X64Operation operation, uint size, bool signed = false)
        {
            byte sib = Take();
            bool byteIndex = sib == 0x0a && size > 8 && !signed;
            if ((sib & 63) != 0x0a || !byteIndex && (8u << (sib >> 6)) != size)
            {
                throw Invalid(start);
            }

            return new(operation, start, size == 64 ? 64u : 32u, ElementWidth: size, Signed: signed, ByteIndex: byteIndex);
        }

        private static InvalidDataException Invalid(int start) =>
            new($"Unmodeled x64 instruction at byte offset {start}.");
    }
}
