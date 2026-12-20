using System.Collections.Generic;
using System.Collections.Immutable;
using System.Reflection.Metadata;
using Zephyr.Native.Arm64;
using static System.Reflection.Metadata.SignatureTypeCode;
using static Zephyr.Verification.Arm64Operation;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    // Look for a complete loop with a zeroed accumulator and a unit stride.
    // The CIL for a foreach may copy the current item into a temporary.
    private ImmutableArray<uint> OptimizeReduction(ImmutableArray<uint> words)
    {
        if (_parameters is not [{ IsSpan: true, Element: Byte or Int32 or UInt32 }] ||
            words.Length is < 10 or > 20)
        {
            return words;
        }

        Arm64Instruction At(int i) => Arm64Instruction.Decode(words[i], i, words.Length, allowLoop: true);
        int guard = words.Length - 4;
        bool count = _parameters[0].Element == Byte;
        if (_result.Element != (count ? Int32 : Int64) ||
            At(guard) is not { Operation: Compare, Width: 32, Left: 3, Right: 1 } ||
            At(guard + 1) is not { Operation: BranchConditional, Test: (int)Condition.Less } back ||
            At(guard + 2) is not { Operation: Or, Destination: 0, Left: 31, Right: 2 } result ||
            result.Width != (count ? 32 : 64) || At(guard + 3).Operation != Return ||
            At(guard - 1) is not { Operation: AddImmediate, Width: 32, Destination: 3, Left: 3, SmallImmediate: 1 })
        {
            return words;
        }

        int body = guard + 1 + back.Displacement;
        if (body < 3 || body > guard - 3 || At(body - 1).Operation != Branch ||
            At(body - 1).Displacement != guard - body + 1 ||
            At(body) is not { Operation: Load, Left: 0, Right: 3, Destination: >= 4 and <= 17 } load)
        {
            return words;
        }

        var zero = new HashSet<int> { 31 };
        for (int i = 0; i < body - 1; i++)
        {
            Arm64Instruction init = At(i);
            if (init.Destination < 2 || !(init is { Operation: MoveZero, Immediate: 0 } ||
                init is { Operation: Or, Left: 31 } && zero.Contains(init.Right)))
            {
                return words;
            }

            zero.Add(init.Destination);
        }

        if (!zero.Contains(2) || !zero.Contains(3))
        {
            return words;
        }

        if (count)
        {
            Arm64Instruction compare = At(body + 1);
            byte? marker = compare switch
            {
                { Operation: CompareImmediate, SmallImmediate: <= 255 } => (byte)compare.SmallImmediate,
                { Operation: Compare, Right: Assembler.Zero } => 0,
                _ => null
            };
            if (load.ElementWidth == 8 && body + 5 == guard && marker.HasValue &&
                compare.Width == 32 && compare.Left == load.Destination &&
                At(body + 2) is { Operation: BranchConditional, Test: (int)Condition.NotEqual, Displacement: 2 } &&
                At(body + 3) is { Operation: AddImmediate, Width: 32, Destination: 2, Left: 2, SmallImmediate: 1 })
            {
                return Assembler.CountBytes(marker.Value);
            }

            return words;
        }

        bool signed = _parameters[0].Element == Int32;
        int term = load.Destination;
        int next = body + 1;
        while (next < guard - 2 && At(next) is { Operation: Or, Left: 31, Destination: >= 4 } move && move.Right == term)
        {
            term = move.Destination;
            next++;
        }

        if (signed && At(next) is { Operation: SignExtend, Width: 64, HighestBit: 31 } widen && widen.Left == term)
        {
            term = widen.Destination;
            next++;
        }

        if (load.ElementWidth == 32 && next == guard - 2 &&
            At(next) is { Operation: Add, Width: 64, Destination: 2, Left: 2 } add && add.Right == term)
        {
            return Assembler.SumWords(signed);
        }

        return words;
    }
}
