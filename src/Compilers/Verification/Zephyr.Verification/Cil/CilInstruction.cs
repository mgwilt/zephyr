using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Reflection.Metadata;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

internal readonly record struct CilInstruction(int Offset, ILOpCode Code, long Operand, int Next, int[]? Targets)
{
    private int Fallthrough => Code is Br or Ret or Throw ? -1 : Next;

    public int LocalSlot => Code switch
    {
        >= Ldloc_0 and <= Ldloc_3 => Code - Ldloc_0,
        >= Stloc_0 and <= Stloc_3 => Code - Stloc_0,
        Ldloc or Ldloc_s or Ldloca or Ldloca_s or Stloc or Stloc_s => (int)Operand,
        _ => -1
    };

    // Keep token decoding and incremental validation on the same list. Each
    // metadata operand must also have a resolved identity before proof reuse.
    public static bool HasToken(ILOpCode code) =>
        code is Call or Newobj or Newarr or Initobj or Ldstr or Ldsflda or Ldtoken or Ldfld or Ldflda or Stfld;

    // Optimized CIL can branch straight to a while condition past an early
    // return. In that form the instruction before the body is a ret. Find
    // the unique external entry instead of assuming a particular jump.
    public static int FindGuard(IEnumerable<CilInstruction> instructions, int start, int end, MethodContract method)
    {
        int guard = -1;
        foreach (CilInstruction instruction in instructions)
        {
            if (instruction.Next == start && instruction.Code is not (Br or Ret or Throw))
            {
                throw CilImage.Unsupported(method, "A fallthrough edge bypasses the loop condition.");
            }

            if (instruction.Offset >= start)
            {
                continue;
            }

            foreach (int target in instruction.Targets ?? [])
            {
                if (target >= start && target <= end)
                {
                    if (target == start || guard != -1 && guard != target)
                    {
                        throw CilImage.Unsupported(method, "Expected a unique entry at the loop condition.");
                    }

                    guard = target;
                }
            }
        }

        return guard != -1 ? guard : throw CilImage.Unsupported(method, "A loop has no external entry.");
    }

    public static Dictionary<int, CilInstruction> Decode(CilBody body, MethodContract method, bool allowLoop = false)
    {
        var instructions = new Dictionary<int, CilInstruction>();
        int position = 0;
        while (position < body.Bytes.Length)
        {
            int start = position;
            int opcode = ReadByte();
            if (opcode == 0xFE)
            {
                opcode = (opcode << 8) | ReadByte();
            }

            var code = (ILOpCode)opcode;
            int[]? targets = null;
            long operand = 0;
            if (code.IsBranch())
            {
                int displacement = code.GetBranchOperandSize() == 1 ? (sbyte)ReadByte() : ReadInt32();
                operand = DecoderRules.RelativeTarget(position, displacement, body.Bytes.Length);
                code = code.GetLongBranch();
                targets = [(int)operand];
            }
            else if (code == Unaligned)
            {
                operand = ReadByte();
                if (operand is not (1 or 2 or 4) || ReadByte() != 0xfe ||
                    (ILOpCode)(0xfe00 | ReadByte()) != Cpblk)
                {
                    throw CilImage.Unsupported(method, "Expected an unaligned initializer copy.");
                }

                // Treat the prefix and copy as one instruction. A branch may
                // never skip the prefix when entering a copy.
                code = Cpblk;
            }
            else if (code == Switch)
            {
                int count = ReadInt32();
                int end = DecoderRules.SwitchEnd(position, count, body.Bytes.Length);
                if (end == -1)
                {
                    throw new BadImageFormatException("Malformed CIL switch.");
                }

                targets = new int[count];
                for (int i = 0; i < count; i++)
                {
                    targets[i] = DecoderRules.RelativeTarget(end, ReadInt32(), body.Bytes.Length);
                }
            }
            else
            {
                operand = code switch
                {
                    Ldarg_s or Ldarga_s or Starg_s or Ldloc_s or Ldloca_s or Stloc_s => ReadByte(),
                    Ldarg or Ldarga or Starg or Ldloc or Ldloca or Stloc => ReadByte() | ReadByte() << 8,
                    Ldc_i4_s => (sbyte)ReadByte(),
                    Ldc_i4 => ReadInt32(),
                    _ when HasToken(code) => ReadInt32(),
                    Ldc_i8 => ReadInt64(),
                    >= Ldarg_0 and <= Stloc_3 or >= Ldc_i4_m1 and <= Ldc_i4_8 or
                    Ldnull or Ldlen or >= Ldelem_i1 and <= Ldelem_i8 or >= Stelem_i1 and <= Stelem_i8 or
                    >= Ldind_i1 and <= Ldind_i8 or >= Stind_i1 and <= Stind_i8 or
                    Nop or Dup or Pop or Ret or Throw or Conv_u or Conv_i or Localloc or Cpblk or Initblk or >= Add and <= Conv_u8 or
                    >= Conv_ovf_i1_un and <= Conv_ovf_u8_un or >= Conv_ovf_i1 and <= Conv_ovf_u8 or
                    Conv_u2 or Conv_u1 or >= Add_ovf and <= Sub_ovf_un or >= Ceq and <= Clt_un => 0,
                    _ => throw CilImage.Unsupported(method, $"Opcode {code} at IL_{start:x4} has no model.")
                };
            }

            instructions.Add(start, new CilInstruction(start, code, operand, position, targets));
        }

        bool backward = false;
        foreach (CilInstruction instruction in instructions.Values)
        {
            if (instruction.Code == Ldlen && !ConsumesLength(instruction.Next))
            {
                throw CilImage.Unsupported(method, "Expected a fixed-width conversion or zero test of an array length.");
            }

            foreach (int target in instruction.Targets ?? [])
            {
                if (!instructions.ContainsKey(target))
                {
                    throw CilImage.Unsupported(method, $"Invalid branch target at IL_{instruction.Offset:x4}.");
                }

                backward |= target < instruction.Next;
            }
        }

        if (!allowLoop && backward && GetAcyclicOrder(instructions) == null)
        {
            throw CilImage.Unsupported(method, "A control-flow cycle has no corresponding source loop.");
        }

        return instructions;

        // ldlen produces a native unsigned integer. The modeled nonnegative
        // Int32 length has the same zero tests on either native width.
        bool ConsumesLength(int offset) =>
            instructions.TryGetValue(offset, out var next) &&
            (next.Code is Conv_i4 or Conv_u4 or Conv_i8 or Conv_u8 or Brtrue or Brfalse ||
                next.Code == Ldc_i4_0 && instructions.TryGetValue(next.Next, out var test) &&
                test.Code is Ceq or Cgt_un);

        int ReadByte()
        {
            if (position >= body.Bytes.Length)
            {
                throw new BadImageFormatException("Truncated CIL instruction.");
            }

            return body.Bytes[position++];
        }

        int ReadInt32()
        {
            (uint value, int next) = OperandReader.Read32(body.Bytes.AsSpan(), position);
            if (next == -1)
            {
                throw new BadImageFormatException("Truncated CIL operand.");
            }

            position = next;
            return unchecked((int)value);
        }

        long ReadInt64()
        {
            (ulong value, int next) = OperandReader.Read64(body.Bytes.AsSpan(), position);
            if (next == -1)
            {
                throw new BadImageFormatException("Truncated CIL operand.");
            }

            position = next;
            return unchecked((long)value);
        }
    }

    // Roslyn can place a shared switch body before one of its guards.
    // A branch to a lower offset need not be a loop. Use Kahn's algorithm
    // to propose an order. Validate every edge against it separately.
    public static CilInstruction[]? GetAcyclicOrder(Dictionary<int, CilInstruction> instructions)
    {
        var counts = new Dictionary<int, int>(instructions.Count);
        int length = 0;
        foreach (CilInstruction instruction in instructions.Values)
        {
            counts.Add(instruction.Offset, 0);
            length = Math.Max(length, instruction.Next);
        }

        foreach (CilInstruction instruction in instructions.Values)
        {
            foreach (int target in instruction.Targets ?? [])
            {
                counts[target]++;
            }

            if (instruction.Fallthrough >= 0)
            {
                if (!counts.ContainsKey(instruction.Next))
                {
                    return null;
                }

                counts[instruction.Next]++;
            }
        }

        // Prefer the original order when several instructions are ready.
        var ready = new PriorityQueue<int, int>();
        foreach ((int offset, int count) in counts)
        {
            if (count == 0)
            {
                ready.Enqueue(offset, offset);
            }
        }

        var ordered = new CilInstruction[instructions.Count];
        int next = 0;
        while (ready.TryDequeue(out int offset, out _))
        {
            CilInstruction instruction = instructions[offset];
            ordered[next++] = instruction;
            foreach (int target in instruction.Targets ?? [])
            {
                Release(target);
            }

            if (instruction.Fallthrough >= 0)
            {
                Release(instruction.Next);
            }
        }

        if (next != ordered.Length)
        {
            return null;
        }

        // Index by the original byte offsets, with zero for any unranked
        // instruction. A strict increase around a cycle is impossible.
        var rank = new int[length];
        for (int i = 0; i < ordered.Length; i++)
        {
            rank[ordered[i].Offset] = i + 1;
        }

        foreach (CilInstruction instruction in instructions.Values)
        {
            if (!ControlFlow.Advances(rank, instruction.Offset, instruction.Fallthrough, instruction.Targets))
            {
                return null;
            }
        }

        return ordered;

        void Release(int target)
        {
            if (--counts[target] == 0)
            {
                ready.Enqueue(target, target);
            }
        }
    }
}
