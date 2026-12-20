using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // Inductive rule. Prove the invariant at entry, forget all values the loop can
    // change, then check an arbitrary iteration and use the negated guard at exit.
    private List<State> ExecuteLoop(ILoopOperation loop, State state)
    {
        IOperation guard;
        Enumeration? enclosing = state.Enumeration;
        ILocalSymbol? element = null;
        ImmutableArray<IOperation> bottom = [];
        if (loop is IForLoopOperation { Condition: { } condition } counted)
        {
            foreach (IOperation initializer in counted.Before)
            {
                if (initializer is not (IVariableDeclarationGroupOperation or IExpressionStatementOperation))
                {
                    throw VerificationFailure.Unsupported(initializer);
                }

                Execute(initializer, state);
            }

            guard = condition;
            bottom = counted.AtLoopBottom;
        }
        else if (loop is IWhileLoopOperation { ConditionIsTop: true, Condition: { } test } whileLoop && !whileLoop.ConditionIsUntil)
        {
            guard = test;
        }
        else if (loop is IForEachLoopOperation enumeration)
        {
            element = BeginEnumeration(enumeration, state);
            guard = enumeration.Collection;
        }
        else
        {
            throw VerificationFailure.Unsupported(loop, "Use a for, foreach or while loop with a head condition.");
        }

        ImmutableArray<IOperation> statements = loop.Body is IBlockOperation block ? block.Operations : [loop.Body];
        var invariants = new List<IOperation>();
        IOperation? measure = null;
        int markerCount = 0;
        foreach (IOperation statement in statements)
        {
            if (statement is not IExpressionStatementOperation { Operation: IInvocationOperation call } ||
                !MethodContract.IsMarker(call.TargetMethod) || call.TargetMethod.Name is not ("Invariant" or "Decreases"))
            {
                break;
            }

            markerCount++;
            if (call.TargetMethod.Name == "Invariant")
            {
                invariants.Add(call.Arguments[0].Value);
            }
            else if (measure == null)
            {
                measure = call.Arguments[0].Value;
            }
            else
            {
                throw new VerificationFailure("ZPH1011", "Specify a single loop measure.", call.Syntax.GetLocation());
            }
        }

        Location location = guard.Syntax.GetLocation();
        IBinaryOperation? counter = CountedLoop(loop, guard, out int initial);
        List<InferredInvariant> inferred = [];
        // Traversal summaries cover a prefix starting at zero. A loop
        // starting later proves its own relationship to the earlier items.
        if (initial == 0 && statements.Length == markerCount + 1)
        {
            if (counter != null)
            {
                inferred = InferTraversal(counter, statements[markerCount], state);
            }
            else if (element != null && invariants.Count == 0)
            {
                inferred = InferEnumeration(state.Enumeration!.View, statements[markerCount]);
            }

            BufferView? traversed = element != null ? state.Enumeration!.View :
                counter?.RightOperand is IPropertyReferenceOperation { Property.Name: "Length", Instance: { } instance } &&
                ReferencedVariable(instance) is { } symbol && state.Bindings.TryGetValue(symbol, out Value value)
                    ? value.Buffer : null;
            if (invariants.Count == 0 && traversed != null &&
                InferAggregate(statements[markerCount], traversed, state) is { } aggregate)
            {
                inferred.Add(aggregate);
            }
        }

        if (element != null && statements.Take(markerCount).SelectMany(s => s.Descendants())
            .OfType<ILocalReferenceOperation>().Any(local => SymbolEqualityComparer.Default.Equals(local.Local, element)))
        {
            throw new VerificationFailure("ZPH1003", "The current element is unavailable at the loop head.", location,
                "Refer to the completed prefix with Iteration(). Use the element inside an assertion in the body.");
        }

        if (invariants.Count != 0)
        {
            inferred.RemoveAll(candidate => candidate.InitializedPrefix == null);
        }

        if (_method.Total && measure == null && counter == null && element == null)
        {
            throw new VerificationFailure("ZPH2010", "This loop needs a decreasing measure to prove termination.", location,
                "Put Decreases(remaining) at the start of the body. It must strictly decrease on every back edge.");
        }

        void Invariants(State at, bool assume, string phase)
        {
            void Apply(BoolExpr property, Location where, string? description = null)
            {
                if (!assume)
                {
                    _prover.Prove(at, property, "ZPH2009", $"The {description ?? "loop"} invariant may fail {phase}.", where,
                        description == null
                            ? "Check the initial values and the state after a complete iteration, including the increment."
                            : "Check the buffer bounds and possible aliases, or supply an explicit loop invariant.");
                }

                Assume(at, property);
            }

            if (counter != null || element != null)
            {
                Value index = counter != null ? Eval(counter.LeftOperand, at) : Value.Number(at.Enumeration!.Index, Word.Int32);
                Value upper = counter != null ? Eval(counter.RightOperand, at) : Value.Number(at.Enumeration!.View.Length, Word.Int32);
                BitVecExpr lower = Z.MkBV(initial, 32);
                BoolExpr bound = element == null
                    ? Z.MkOr(Z.MkEq(index.Bits, lower), Z.MkBVSLE(index.Bits, upper.Bits))
                    : Z.MkOr(Z.MkEq(index.Bits, upper.Bits), Z.MkBVSLT(index.Bits, upper.Bits));
                Apply(Z.MkAnd(Z.MkBVSGE(index.Bits, lower), bound), location);
                foreach (InferredInvariant candidate in inferred)
                {
                    if (assume && candidate.InitializedPrefix is { } view)
                    {
                        // Initialization is monotone. Extend the guaranteed
                        // entry bits at the arbitrary head only. Entry and
                        // back edges must prove coverage from actual stores.
                        MarkInitialized(at, view with { Length = index.Bits });
                    }

                    Apply(candidate.Property(at, index.Bits), location, candidate.Description);
                }
            }

            CheckLoopRefinements(at, location, assume);
            foreach (IOperation invariant in invariants)
            {
                Apply(Eval(invariant, at, new Frame(_entry, true)).Condition, invariant.Syntax.GetLocation());
            }
        }

        Value? Measure(State at)
        {
            if (measure != null)
            {
                return Eval(measure, at, new Frame(_entry, true));
            }

            if (counter != null && _method.Total)
            {
                return _numbers.Binary(at, BinaryOperatorKind.Subtract,
                    Eval(counter.RightOperand, at), Eval(counter.LeftOperand, at), true, location);
            }

            if (element != null && _method.Total)
            {
                Enumeration current = at.Enumeration!;
                return Value.Number(Z.MkBVSub(current.View.Length, current.Index), Word.Int32);
            }

            return null;
        }

        State? loopEntry = _options.CheckIntermediateLanguage ? state.Fork() : null;
        Invariants(state, false, "before the first iteration");
        State head = state.Fork();
        ForgetLoopWrites(loop, head);
        if (counter != null)
        {
            _prover.TrackLoopIndex(Eval(counter.LeftOperand, head).Bits);
        }
        else if (element != null)
        {
            BitVecExpr index = Z.MkBVConst(FreshName("foreach.index"), 32);
            head.Enumeration = head.Enumeration! with { Index = index };
            _prover.TrackLoopIndex(index);
            _prover.Track($"{_witnessPrefix}$iteration@{_compilation.Map(location).Line}", Value.Number(index, Word.Int32));
        }
        else if (guard is IBinaryOperation
        {
            OperatorKind: BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual,
            LeftOperand.Type.SpecialType: SpecialType.System_Int32
        } test &&
            test.LeftOperand is ILocalReferenceOperation or IParameterReferenceOperation or
                IFieldReferenceOperation { Instance: ILocalReferenceOperation or IParameterReferenceOperation })
        {
            // Instantiating a quantified prefix at this position is useful
            // even for a manually advanced cursor such as plan.Count. This
            // infers neither bounds nor progress for an arbitrary while loop.
            _prover.TrackLoopIndex(Eval(test.LeftOperand, head).Bits);
        }

        Invariants(head, true, "");
        SourceLoop? sourceLoop = null;
        if (loopEntry != null)
        {
            head.Origin = _sourceLoops.Count + 1;
            sourceLoop = new SourceLoop(loopEntry, head.Fork(), location, _enclosingLoop);
            _enclosingLoop = sourceLoop;
            _sourceLoops.Add(sourceLoop);
        }

        BoolExpr enter = element == null ? Eval(guard, head).Condition :
            Z.MkBVSLT(head.Enumeration!.Index, head.Enumeration.View.Length);
        State iteration = head.Fork(enter);
        Value? previous = Measure(iteration);
        Location measureLocation = measure?.Syntax.GetLocation() ?? location;
        if (previous is { } original)
        {
            CheckMeasure(iteration, original, measureLocation);
        }

        var exits = new List<State> { head.Fork(Z.MkNot(enter)) };
        if (element != null)
        {
            BindElement(iteration, element, location);
        }

        _breaks.Push(exits);
        _continues.Push([]);
        List<State> steps = loop.Body is IBlockOperation body
            ? ExecuteBlock(body, iteration, markerCount) : ExecuteSequence(statements, [iteration]);
        steps.AddRange(_continues.Pop());
        _breaks.Pop();
        foreach (State step in ExecuteSequence(bottom, steps))
        {
            if (element != null)
            {
                AdvanceEnumeration(step, element, location);
            }

            sourceLoop?.Steps.Add(step.Fork());
            Invariants(step, false, "after an iteration");
            if (previous is { } before && Measure(step) is { } after)
            {
                CheckProgress(step, before, after, measureLocation);
            }
        }

        if (element != null)
        {
            foreach (State exit in exits)
            {
                exit.Enumeration = enclosing;
                exit.Bindings.Remove(element);
            }
        }

        _enclosingLoop = sourceLoop?.Parent;
        return exits;
    }

    // Infer the common nonnegative counter invariant only for a tightly constrained
    // syntax. It goes through the same entry and preservation proofs as a written one.
    private static IBinaryOperation? CountedLoop(ILoopOperation loop, IOperation guard, out int initial)
    {
        initial = 0;
        if (loop is IForLoopOperation { Before.Length: 1, AtLoopBottom.Length: 1 } counted &&
            guard is IBinaryOperation
            {
                OperatorKind: BinaryOperatorKind.LessThan,
                LeftOperand: ILocalReferenceOperation { Type.SpecialType: SpecialType.System_Int32 } left,
                RightOperand: ILocalReferenceOperation or IParameterReferenceOperation or IPropertyReferenceOperation or ILiteralOperation
            } comparison &&
            counted.AtLoopBottom[0] is IExpressionStatementOperation
            {
                Operation: IIncrementOrDecrementOperation { Kind: OperationKind.Increment, Target: ILocalReferenceOperation inc }
            } && SymbolEqualityComparer.Default.Equals(left.Local, inc.Local) &&
            counted.Before[0].DescendantsAndSelf().OfType<IVariableDeclaratorOperation>().FirstOrDefault(v =>
                SymbolEqualityComparer.Default.Equals(v.Symbol, left.Local))?.Initializer?.Value.ConstantValue
                is { HasValue: true, Value: int start and >= 0 })
        {
            initial = start;
            return comparison;
        }

        return null;
    }

    private void ForgetLoopWrites(ILoopOperation loop, State head)
    {
        var symbols = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        bool writesMemory = false;
        foreach (IOperation operation in loop.DescendantsAndSelf())
        {
            if (operation is IInvocationOperation { TargetMethod.Name: "Ghost" } ghost &&
                MethodContract.IsMarker(ghost.TargetMethod) && ReadGhost(ghost) is { Declaration: false } assignment)
            {
                symbols.Add(assignment.Target);
            }

            IOperation? target = operation switch
            {
                IAssignmentOperation store => store.Target,
                IIncrementOrDecrementOperation step => step.Target,
                IArgumentOperation { Parameter.RefKind: RefKind.Out, Value: ILocalReferenceOperation local } => local,
                _ => null
            };

            if (target != null)
            {
                if (operation is IDeconstructionAssignmentOperation)
                {
                    foreach (IOperation part in target.DescendantsAndSelf())
                    {
                        if (ReferencedVariable(part) is { } destination)
                        {
                            symbols.Add(destination);
                        }
                    }
                }
                else if (target is IFieldReferenceOperation { Instance: { } receiver } &&
                    ReferencedVariable(receiver) is { } tuple)
                {
                    symbols.Add(tuple);
                }
                else if (ReferencedVariable(target) is { } variable)
                {
                    symbols.Add(variable);
                }
                else
                {
                    writesMemory = true;
                }
            }

            if (operation is IInvocationOperation call && (IsSpanWrite(call.TargetMethod) ||
                BinaryPrimitive.Resolve(call.TargetMethod) is { Writes: true } ||
                _contracts.TryGetValue(call.TargetMethod, out MethodContract? callee) && callee.HasWrites))
            {
                writesMemory = true;
            }
        }

        foreach (ISymbol symbol in symbols)
        {
            if (!head.Bindings.ContainsKey(symbol))
            {
                continue;
            }

            ITypeSymbol type = symbol is ILocalSymbol local ? local.Type : ((IParameterSymbol)symbol).Type;
            Value arbitrary = BoundMember.Type(type) is { } bound
                ? ArbitraryBound(bound, symbol.Name + ".head")
                : FreshValue(type, symbol.Name + ".head", symbol.Locations[0]);
            head.Bindings[symbol] = arbitrary;
            _prover.Track($"{_witnessPrefix}{symbol.Name}@{loop.Syntax.GetLocation().GetLineSpan().StartLinePosition.Line + 1}", arbitrary);
        }

        if (writesMemory)
        {
            // A local allocation can survive only through an interior slice.
            // Forget its entire original extent, irrespective of the bound views.
            foreach (BufferView view in _writes.Concat(head.Allocations))
            {
                if (view.LiteralBase == null)
                {
                    ReplaceRegion(head, view, FreshMemory(view.Element));
                }
            }
        }
    }
}
