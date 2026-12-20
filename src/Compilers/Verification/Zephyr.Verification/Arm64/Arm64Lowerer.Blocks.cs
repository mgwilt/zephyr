using System.Collections.Immutable;
using System.Linq;
using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Zephyr.Native.Arm64;
using static Zephyr.Verification.Arm64Operation;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    // Select by operations, not by method name or source text. These checks
    // only identify a candidate. Validation must independently establish
    // non-overlap, bounds and a simulation of the actual source loop.
    private ImmutableArray<uint> OptimizeBlocks(ImmutableArray<uint> words)
    {
        if (_locals is not [{ IsScalar: true, Element: SignatureTypeCode.Int32 }])
        {
            return words;
        }

        if (_parameters is [{ IsSpan: true, Element: SignatureTypeCode.Byte },
            { IsScalar: true, Element: SignatureTypeCode.Byte }] && _result.Element == SignatureTypeCode.Int32)
        {
            return OptimizeByteSearch(words);
        }

        if (_parameters is [{ Kind: CilKind.Span, Element: SignatureTypeCode.Byte },
            { IsScalar: true, Element: SignatureTypeCode.Int32 }])
        {
            return OptimizeFill(words);
        }

        if (words.Length != 8 || !_method.Symbol.ReturnsVoid ||
            _parameters is not [{ IsSpan: true, Element: SignatureTypeCode.Byte }, { Kind: CilKind.Span }] ||
            _method.ExclusiveParameters.IsEmpty && !_method.OfKind("Requires").Any(c => SeparatesInputs(c.Expression)))
        {
            return words;
        }

        Arm64Instruction At(int i) => Arm64Instruction.Decode(words[i], i, words.Length, allowLoop: true);
        if (At(0) is { Operation: Or, Width: 32, Destination: 4, Left: 31, Right: 31 } &&
            At(1) is { Operation: Branch, Displacement: 4 } &&
            At(2) is { Operation: Load, ElementWidth: 8, Left: 0, Right: 4 } load &&
            At(3) is { Operation: Store, ElementWidth: 8, Left: 2, Right: 4 } store &&
            store.Destination == load.Destination &&
            At(4) is { Operation: AddImmediate, Width: 32, Destination: 4, Left: 4, SmallImmediate: 1 } &&
            At(5) is { Operation: Compare, Width: 32, Left: 4, Right: 1 } &&
            At(6) is { Operation: BranchConditional, Test: (int)Condition.Less, Displacement: -4 } &&
            At(7).Operation == Return)
        {
            return Assembler.WriteBytes(fill: null, returnCount: false);
        }

        return words;
    }

    private static ImmutableArray<uint> OptimizeByteSearch(ImmutableArray<uint> words)
    {
        // for (i = 0; i < input.Length; i++) if (input[i] == marker) return i;
        // Keep the exact not-found path. Narrow byte parameters are normalized
        // before the body to meet the loop's canonical stack representation.
        if (words.Length is < 13 or > 16)
        {
            return words;
        }

        Arm64Instruction At(int i) => Arm64Instruction.Decode(words[i], i, words.Length, allowLoop: true);
        if (At(0) is { Operation: ZeroExtend, Width: 32, Left: 2, Destination: 2, HighestBit: 7 } &&
            At(1) is { Operation: Or, Width: 32, Destination: 3, Left: 31, Right: 31 } &&
            At(2) is { Operation: Branch, Displacement: 7 } &&
            At(3) is { Operation: Load, ElementWidth: 8, Left: 0, Right: 3, Destination: >= 4 } load &&
            At(4) is { Operation: Compare, Width: 32, Right: 2 } compare && compare.Left == load.Destination &&
            At(5) is { Operation: BranchConditional, Test: (int)Condition.NotEqual, Displacement: 3 } &&
            At(6) is { Operation: Or, Width: 32, Left: 31, Right: 3, Destination: 0 } &&
            At(7).Operation == Return &&
            At(8) is { Operation: AddImmediate, Width: 32, Destination: 3, Left: 3, SmallImmediate: 1 } &&
            At(9) is { Operation: Compare, Width: 32, Left: 3, Right: 1 } &&
            At(10) is { Operation: BranchConditional, Test: (int)Condition.Less, Displacement: -7 } &&
            At(words.Length - 1).Operation == Return)
        {
            for (int i = 11; i < words.Length - 1; i++)
            {
                if (At(i).Operation is not (MoveZero or MoveKeep or Or))
                {
                    return words;
                }
            }

            return Assembler.FindByte(words);
        }

        return words;
    }

    private ImmutableArray<uint> OptimizeFill(ImmutableArray<uint> words)
    {
        Arm64Instruction At(int i) => Arm64Instruction.Decode(words[i], i, words.Length, allowLoop: true);
        bool returnCount = !_method.Symbol.ReturnsVoid;
        int guard = words.Length - (returnCount ? 4 : 3);
        if (guard is not (4 or 5) ||
            At(0) is not { Operation: Or, Width: 32, Destination: 3, Left: 31, Right: 31 } ||
            At(1).Operation != Branch || At(1).Displacement != guard - 1 ||
            At(guard - 2) is not { Operation: Store, ElementWidth: 8, Left: 0, Right: 3 } store ||
            At(guard - 1) is not { Operation: AddImmediate, Width: 32, Destination: 3, Left: 3, SmallImmediate: 1 } ||
            At(guard) is not { Operation: Compare, Width: 32, Left: 3, Right: 2 } ||
            At(guard + 1) is not { Operation: BranchConditional, Test: (int)Condition.Less } back ||
            back.Displacement != 1 - guard ||
            returnCount && At(guard + 2) is not { Operation: Or, Width: 32, Destination: 0, Left: 31, Right: 2 } ||
            At(words.Length - 1).Operation != Return)
        {
            return words;
        }

        if (guard == 4 && store.Destination == 31)
        {
            return Assembler.WriteBytes(fill: 0, returnCount);
        }

        return guard == 5 && At(2) is { Operation: MoveZero, HalfOffset: 0, Immediate: <= 255 } fill &&
            fill.Destination == store.Destination ? Assembler.WriteBytes((byte)fill.Immediate, returnCount) : words;
    }

    private static bool SeparatesInputs(IOperation condition)
    {
        if (condition is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } conjunction)
        {
            return SeparatesInputs(conjunction.LeftOperand) || SeparatesInputs(conjunction.RightOperand);
        }

        return condition is IInvocationOperation { TargetMethod.Name: "Disjoint", Arguments: [var left, var right] } call &&
            MethodContract.IsMarker(call.TargetMethod) && (Input(left), Input(right)) is (0, 1) or (1, 0);

        static int Input(IArgumentOperation argument)
        {
            var value = argument.Value;
            while (value is IConversionOperation conversion)
            {
                value = conversion.Operand;
            }

            return value is IParameterReferenceOperation input ? input.Parameter.Ordinal : -1;
        }
    }
}
