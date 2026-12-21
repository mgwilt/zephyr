using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // For a descending traversal the upper bound is the value already
    // evaluated by the initializer. Never evaluate that expression again.
    private sealed record LoopCounter(IBinaryOperation Test, int Floor, BitVecExpr? Start = null)
    {
        public bool Descending => Start != null;
        public bool CoversZero => Descending || Floor == 0;
        public bool ExclusiveCountdown => Descending && Floor == 0;

        public BitVecExpr Remaining(BitVecExpr index) =>
            Floor == -1 ? index.Context.MkBVAdd(index, index.Context.MkBV(1, 32)) : index;
    }

    // Recognizing the shape only proposes an invariant and a ranking function.
    // They still need entry and preservation proofs on every back edge.
    private static LoopCounter? CountedLoop(ILoopOperation loop, IOperation guard, State entry)
    {
        if (loop is not IForLoopOperation { Before.Length: 1, AtLoopBottom.Length: 1 } counted ||
            guard is not IBinaryOperation
            {
                OperatorMethod: null,
                LeftOperand: ILocalReferenceOperation { Type.SpecialType: SpecialType.System_Int32 } left,
                RightOperand.Type.SpecialType: SpecialType.System_Int32
            } test ||
            counted.AtLoopBottom[0] is not IExpressionStatementOperation step ||
            counted.Before[0].DescendantsAndSelf().OfType<IVariableDeclaratorOperation>().FirstOrDefault(v =>
                SymbolEqualityComparer.Default.Equals(v.Symbol, left.Local))?.Initializer is not { } initializer)
        {
            return null;
        }

        BinaryOperatorKind? direction = UnitStep(step.Operation, left.Local);
        if (direction == BinaryOperatorKind.Add && test.OperatorKind == BinaryOperatorKind.LessThan &&
            test.RightOperand is ILocalReferenceOperation or IParameterReferenceOperation or IPropertyReferenceOperation or ILiteralOperation &&
            initializer.Value.ConstantValue is { HasValue: true, Value: int start and >= 0 })
        {
            return new LoopCounter(test, start);
        }

        if (direction == BinaryOperatorKind.Subtract && test.RightOperand.ConstantValue is { HasValue: true, Value: int bound } &&
            entry.Bindings.TryGetValue(left.Local, out Value value) && value.Type == Word.Int32)
        {
            BitVecExpr first = value.Bits;
            return (test.OperatorKind, bound) switch
            {
                (BinaryOperatorKind.GreaterThanOrEqual, 0) or (BinaryOperatorKind.GreaterThan, -1) => new(test, -1, first),
                (BinaryOperatorKind.GreaterThan, 0) or (BinaryOperatorKind.GreaterThanOrEqual, 1) => new(test, 0, first),
                _ => null
            };
        }

        return null;
    }

    private static BinaryOperatorKind? UnitStep(IOperation step, ILocalSymbol index)
    {
        bool IsIndex(IOperation variable) => variable is ILocalReferenceOperation reference &&
            SymbolEqualityComparer.Default.Equals(index, reference.Local);

        return step switch
        {
            IIncrementOrDecrementOperation { OperatorMethod: null } change when IsIndex(change.Target) =>
                change.Kind == OperationKind.Increment ? BinaryOperatorKind.Add : BinaryOperatorKind.Subtract,
            ICompoundAssignmentOperation
            {
                OperatorMethod: null, Value.ConstantValue: { HasValue: true, Value: 1 }
            } update when IsIndex(update.Target) => update.OperatorKind,
            ISimpleAssignmentOperation
            {
                Value: IBinaryOperation
                {
                    OperatorMethod: null, RightOperand.ConstantValue: { HasValue: true, Value: 1 }
                } binary
            } assign when IsIndex(assign.Target) && IsIndex(binary.LeftOperand) => binary.OperatorKind,
            _ => null
        };
    }
}
