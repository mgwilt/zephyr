using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private sealed record InferredInvariant(string Description, Func<State, BitVecExpr, BoolExpr> Property,
        BufferView? InitializedPrefix = null);

    // Only propose formulas here. ExecuteLoop checks them by induction exactly as it
    // checks source annotations. The snapshot is from loop entry, after any setup.
    private List<InferredInvariant> InferTraversal(IBinaryOperation counter, IOperation statement, State entry)
    {
        var result = new List<InferredInvariant>();
        var requested = _method.OfKind("Ensures")
            .SelectMany(clause => clause.Expression.DescendantsAndSelf().OfType<IInvocationOperation>())
            .Where(call => MethodContract.IsMarker(call.TargetMethod))
            .Select(call => call.TargetMethod.Name).ToHashSet(StringComparer.Ordinal);
        ISymbol index = ReferencedVariable(counter.LeftOperand)!;
        BitVecExpr zero = Z.MkBV(0, 32);

        BufferView? Indexed(IOperation operation)
        {
            if (ElementParts(operation) is { } parts &&
                SymbolEqualityComparer.Default.Equals(ReferencedVariable(parts.Offset), index) &&
                ReferencedVariable(parts.Receiver) is { } symbol && entry.Bindings.TryGetValue(symbol, out Value value))
            {
                return value.Buffer;
            }

            return null;
        }

        BitVecExpr? StableOperand(IOperation operation, Word element)
        {
            if (operation.ConstantValue is { HasValue: true, Value: { } constant } && Word.From(operation.Type) == element)
            {
                return _numbers.Constant(constant, element).Bits;
            }

            return ReferencedVariable(operation) is { } symbol && !SymbolEqualityComparer.Default.Equals(symbol, index) &&
                entry.Bindings.TryGetValue(symbol, out Value value) && value.Type == element ? value.Bits : null;
        }

        if (statement is IExpressionStatementOperation { Operation: ISimpleAssignmentOperation { IsRef: false } store } &&
            Indexed(store.Target) is { } destination)
        {
            if (destination.StackSlot is int slot)
            {
                result.Add(new("inferred initialized prefix", (at, i) =>
                    Z.MkAnd(Z.MkBVULE(i, destination.Length), EveryIndex(zero, i, j =>
                        (BoolExpr)Z.MkSelect(at.StackInitialization[slot], destination.Relative(j)))), destination));
            }

            bool preserveSuffix = requested.Contains("UnchangedFrom");
            if ((requested.Contains("PrefixEquals") || requested.Contains("ForAll")) &&
                Indexed(store.Value) is { } source && source.Element == destination.Element)
            {
                result.Add(new("inferred copied prefix", (at, i) =>
                {
                    BoolExpr copied = EveryIndex(zero, i,
                        j => Z.MkEq(Read(at, destination, j), Read(entry, source, j)));
                    _prover.TrackPredicate(copied, at,
                        [source with { Snapshot = source.Snapshot ?? entry.Memory[source.Element] }, destination]);
                    return Z.MkAnd(Z.MkBVULE(i, destination.Length), Z.MkBVULE(i, source.Length), copied);
                }));
            }
            else if ((requested.Contains("AllEqual") || requested.Contains("ForAll")) &&
                StableOperand(store.Value, destination.Element) is { } fill)
            {
                result.Add(new("inferred uniform prefix", (at, i) =>
                {
                    BoolExpr uniform = EveryIndex(zero, i, j => Z.MkEq(Read(at, destination, j), fill));
                    _prover.TrackPredicate(uniform, at, [destination]);
                    return Z.MkAnd(Z.MkBVULE(i, destination.Length), uniform);
                }));
            }

            else if (requested.Contains("ForAll"))
            {
                // For an element-wise transform, try the actual postcondition
                // over the completed prefix. The rest of the view still equals
                // loop entry, which allows in-place transforms to read data[i].
                foreach (Clause clause in _method.OfKind("Ensures"))
                {
                    if (clause.Expression is IInvocationOperation call && IsElementProperty(call, destination))
                    {
                        preserveSuffix = true;
                        result.Add(new("inferred transformed prefix", (at, i) =>
                            Quantifier(call, WithEntryBindings(_entry, at), new Frame(_entry, true), i).Condition));
                    }
                }
            }

            if (preserveSuffix)
            {
                result.Add(new("inferred unchanged suffix", (at, i) =>
                {
                    BoolExpr unchanged = EveryIndex(i, destination.Length,
                        j => Z.MkEq(Read(at, destination, j), Read(entry, destination, j)));
                    _prover.TrackPredicate(unchanged, at, [destination,
                        destination with { Snapshot = destination.Snapshot ?? entry.Memory[destination.Element] }]);
                    return Z.MkAnd(Z.MkBVULE(i, destination.Length), unchanged);
                }));
            }
        }
        else if ((requested.Contains("ForAll") || requested.Contains("Exists")) && statement is IConditionalOperation
        {
            Condition: IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals, OperatorMethod: null } comparison,
            WhenTrue: IReturnOperation or IBlockOperation { Operations: [IReturnOperation] },
            WhenFalse: null
        })
        {
            InferSearch(comparison.LeftOperand, comparison.RightOperand);
            InferSearch(comparison.RightOperand, comparison.LeftOperand);
        }

        return result;

        void InferSearch(IOperation item, IOperation key)
        {
            // Roslyn promotes small integer operands to int before comparison.
            static IOperation Unpromote(IOperation operand) => operand is IConversionOperation
            {
                IsImplicit: true, Conversion.IsNumeric: true, Type.SpecialType: SpecialType.System_Int32,
                Operand: { } source
            } && Word.From(source.Type) is { Width: < 32 } ? source : operand;

            if (Indexed(Unpromote(item)) is { } items && StableOperand(Unpromote(key), items.Element) is { } value)
            {
                result.Add(new("inferred absence of earlier matches", (at, i) =>
                    Z.MkAnd(Z.MkBVULE(i, items.Length),
                        EveryIndex(zero, i, j => Z.MkNot(Z.MkEq(Read(at, items, j), value))))));
            }
        }
    }

    // A single accumulator and a matching result clause suggest a prefix
    // equality. We do not assume that the loop actually implements a sum
    // or count. Both the empty prefix and each transition must verify.
    private InferredInvariant? InferAggregate(IOperation body, BufferView view, State entry)
    {
        if (body.DescendantsAndSelf().Select(operation => operation switch
        {
            IAssignmentOperation assignment => ReferencedVariable(assignment.Target),
            IIncrementOrDecrementOperation increment => ReferencedVariable(increment.Target),
            _ => null
        }).OfType<ILocalSymbol>().ToArray() is not [var local] ||
            !entry.Bindings.TryGetValue(local, out Value initial) || initial.Type == null)
        {
            return null;
        }

        foreach (Clause clause in _method.OfKind("Ensures"))
        {
            if (clause.Expression is IBinaryOperation
                {
                    OperatorKind: BinaryOperatorKind.Equals,
                    LeftOperand: IInvocationOperation { TargetMethod.Name: "Result" } result,
                    RightOperand: IInvocationOperation { TargetMethod.Name: "Sum" or "CountOf" } aggregate
                } && MethodContract.IsMarker(result.TargetMethod) && MethodContract.IsMarker(aggregate.TargetMethod) &&
                initial.Type == Word.From(aggregate.Type) && IsLoopView(aggregate, view, allowSlices: true))
            {
                return new InferredInvariant($"inferred {aggregate.TargetMethod.Name} prefix", (state, index) =>
                {
                    Value total = Aggregate(aggregate, WithEntryBindings(_entry, state), new Frame(_entry, true), index);
                    return Z.MkAnd(Z.MkBVULE(index, view.Length), Z.MkEq(state.Bindings[local].Bits, total.Bits));
                });
            }
        }

        return null;
    }

    private bool IsElementProperty(IInvocationOperation call, BufferView destination)
    {
        return call.TargetMethod is { Name: "ForAll", IsGenericMethod: true } && MethodContract.IsMarker(call.TargetMethod) &&
            IsLoopView(call, destination, allowSlices: false);
    }

    private bool IsLoopView(IInvocationOperation call, BufferView destination, bool allowSlices)
    {
        if (call.Descendants().OfType<IInvocationOperation>().Any(c => c.TargetMethod.Name == "Result" &&
                MethodContract.IsMarker(c.TargetMethod)))
        {
            return false;
        }

        // A slice with the same backing parameter can suggest an aggregate
        // invariant. Prove the prefix length fits as well as its value. No
        // relationship between the two offsets is assumed.
        IOperation view = call.Arguments[0].Value;
        while (true)
        {
            switch (view)
            {
                case IConversionOperation { IsImplicit: true } conversion:
                    view = conversion.Operand;
                    break;
                case IInvocationOperation { TargetMethod.Name: "Old" } old when MethodContract.IsMarker(old.TargetMethod):
                    view = old.Arguments[0].Value;
                    break;
                case IInvocationOperation { TargetMethod.Name: "Slice", Instance: { } receiver }
                    when allowSlices && IsSpan(receiver.Type):
                    view = receiver;
                    break;
                case IImplicitIndexerReferenceOperation { Argument: IRangeOperation } range when allowSlices:
                    view = range.Instance;
                    break;
                default:
                    return view is IParameterReferenceOperation parameter &&
                        _entry.Bindings[parameter.Parameter].Buffer is { } original &&
                        (allowSlices ? original.Base.Equals(destination.Base) : original == destination with { Borrower = null });
            }
        }
    }
}
