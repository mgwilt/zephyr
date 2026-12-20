using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private Value Invoke(IInvocationOperation call, State state, Frame? frame)
    {
        IMethodSymbol method = call.TargetMethod;
        if (method is
            {
                IsStatic: true, Name: "Empty", Arity: 1, ContainingType.SpecialType: SpecialType.System_Array,
                Parameters.IsEmpty: true
            } && ElementType(method.ReturnType) != null &&
            CilImage.ParameterType(method.ReturnType) is { Kind: CilKind.Array } arrayType)
        {
            return EmptyArray(state, arrayType);
        }

        if (frame == null && ToArraySource(call) is { } source)
        {
            return ToArray(state, GetBuffer(Eval(source, state), call), call.Syntax.GetLocation());
        }

        if (MethodContract.IsMarker(method))
        {
            if (frame == null)
            {
                throw new VerificationFailure("ZPH1003", $"'{method.Name}' is not valid in this position.", call.Syntax.GetLocation(),
                    "Put contracts before all executable statements and loop annotations at the start of the loop body.");
            }

            return Specification(call, state, frame);
        }

        if (_contracts.TryGetValue(method, out MethodContract? lemma) && lemma.IsLemma)
        {
            if (frame != null || call.Parent is not IExpressionStatementOperation)
            {
                throw InvalidLemma(call.Syntax.GetLocation(), "A lemma call must be a standalone statement.");
            }

            ApplyLemma(lemma, call, state);
            return default;
        }

        if (call.Instance is { } record && method is { Name: "Equals", Parameters: [var other] } &&
            ProductShape.Get(record.Type) is { IsRecord: true } &&
            SymbolEqualityComparer.Default.Equals(method.ContainingType, record.Type) &&
            SymbolEqualityComparer.Default.Equals(other.Type, record.Type))
        {
            return Value.Boolean(EqualValues(Eval(record, state, frame), Eval(call.Arguments[0].Value, state, frame)));
        }

        if (BinaryPrimitive.Resolve(method) is { } primitive)
        {
            return InvokeBinaryPrimitive(primitive, call, state, frame);
        }

        if (BoundMember.Resolve(method) is { } bound)
        {
            SliceBounds? instance = call.Instance == null ? null : Eval(call.Instance, state, frame).Bounds;
            Value[] values = Arguments(call, state, frame);
            return ApplyBoundMember(bound, instance, values.Length == 0 ? default : values[0], default,
                state, call.Syntax.GetLocation()).WithNames(method.ReturnType);
        }

        bool framework = MethodContract.IsFrameworkType(method.ContainingType);
        if (frame == null && !_contracts.ContainsKey(method) && !IsSpan(method.ContainingType) &&
            !(framework && method.ContainingType.ToDisplayString() is "System.Math" or "System.MemoryExtensions"))
        {
            throw MissingContract(call);
        }

        Value? receiver = call.Instance is null ? null : Eval(call.Instance, state, frame);
        Value[] arguments = Arguments(call, state, frame);
        if (IsSpan(method.ContainingType) && method.Name == "Slice" && receiver?.Buffer is { } span)
        {
            return Slice(span, arguments, state, call);
        }

        if (IsSpanWrite(method) && receiver?.Buffer is { } view)
        {
            return ExecuteSpanWrite(call, view, arguments, state, frame);
        }

        if (framework)
        {
            switch (method.ContainingType.ToDisplayString())
            {
                case "System.Math":
                    return MathIntrinsic(method.Name, arguments, state, call.Syntax.GetLocation());
                case "System.MemoryExtensions" when _prover.Layer == "binding" && method.Name == "Overlaps" &&
                    arguments is [{ Buffer: { } first }, { Buffer: { } second }] && first.Element == second.Element:
                    return Value.Boolean(Z.MkNot(Disjoint(first, second)));
                case "System.MemoryExtensions" when ArraySpan.Resolve(method) is { } slice &&
                    arguments[0].Buffer is { IsArray: true } array:
                    return ArrayView(array, slice.Start == null ? _numbers.Constant(0, Word.Int32) : arguments[1],
                        slice.HasCount ? arguments[2] : null, state, call.Syntax.GetLocation());
            }
        }

        if (!_contracts.TryGetValue(method, out MethodContract? callee))
        {
            if (frame != null)
            {
                throw VerificationFailure.Unsupported(call, "Only models and supported pure intrinsics are permitted in specifications.");
            }

            throw MissingContract(call);
        }

        if (frame != null && !callee.IsModel)
        {
            throw new VerificationFailure("ZPH1012", $"'{callee.Name}' is not a model.", call.Syntax.GetLocation(),
                "Use a pure model expression in specifications or move this call into executable code.", related: callee.Location);
        }

        if (frame == null && !state.Loans.IsEmpty)
        {
            foreach (Value argument in arguments)
            {
                if (argument.Buffer is { } argumentView)
                {
                    CheckLoanAccess(state, argumentView, call.Syntax.GetLocation(), write: false);
                }
            }
        }

        return ApplyContract(callee, arguments, state, call.Syntax.GetLocation(), call.Parent is IExpressionStatementOperation);
    }

    private static VerificationFailure MissingContract(IInvocationOperation call) =>
        new("ZPH1006", $"No verified contract for '{call.TargetMethod.ToDisplayString()}'.", call.Syntax.GetLocation(),
            "Verify the callee locally, import a verified library, or move this call outside the verified boundary.");

    private Value[] Arguments(IInvocationOperation call, State state, Frame? frame) =>
        Arguments(call.Arguments, state, frame);

    private Value[] Arguments(ImmutableArray<IArgumentOperation> operands, State state, Frame? frame)
    {
        var arguments = new Value[operands.Length];
        foreach (IArgumentOperation argument in operands)
        {
            if (argument.Parameter == null || argument.Parameter.RefKind != RefKind.None ||
                argument.Parameter.Ordinal >= arguments.Length)
            {
                throw VerificationFailure.Unsupported(argument);
            }

            arguments[argument.Parameter.Ordinal] = Eval(argument.Value, state, frame);
        }

        return arguments;
    }

    private Value ApplyContract(MethodContract callee, Value[] arguments, State state, Location location, bool standalone)
    {
        Dependencies.Add(callee.Name);
        if (callee.IsModel)
        {
            return ExpandModel(callee, arguments, state, location);
        }

        if (_method.NoAlloc && !callee.NoAlloc)
        {
            throw new VerificationFailure("ZPH2007", $"'{callee.Name}' does not guarantee NoAlloc.", location,
                "Verify the callee with NoAlloc before calling it here.", related: callee.Location);
        }

        if (_method.Total && !callee.Total)
        {
            throw new VerificationFailure("ZPH2010", $"'{callee.Name}' has no termination guarantee.", location,
                "Prove the callee total before using it in a total method.", related: callee.Location);
        }

        State initial = BindCall(callee, arguments, state, location);
        _hasOrdinaryCalls = true;
        if (_expansion != null)
        {
            return ExecuteInline(callee, state, initial, location);
        }

        foreach (Clause clause in callee.OfKind("ThrowsWhen"))
        {
            BoolExpr condition = Eval(clause.Expression, initial, new Frame(initial)).Condition;
            _prover.Prove(initial, Z.MkNot(condition), "ZPH2012", "The callee may throw on this path.", location,
                "Exclude the declared exceptional case before the call.", clause.Location);
        }

        CheckRecursion(callee, state, initial, location);

        if (!standalone && callee.HasWrites)
        {
            throw new VerificationFailure("ZPH1002", "A call with a write set must be a standalone statement.", location);
        }

        int output = 0;
        foreach (IParameterSymbol parameter in callee.ExclusiveParameters)
        {
            ForgetRegion(initial.Bindings[parameter].Buffer!);
        }

        foreach (Clause clause in callee.OfKind("Modifies"))
        {
            ForgetRegion(GetBuffer(Eval(clause.Expression, initial, new Frame(initial)), clause.Expression));
        }

        void ForgetRegion(BufferView region)
        {
            RequireWritable(state, region, location);
            ArrayExpr updated = _options.CheckIntermediateLanguage
                ? (ArrayExpr)CallOutput(callee, arguments, initial, output++, initial.Memory[region.Element].Sort)
                : FreshMemory(region.Element);
            ReplaceRegion(state, region, updated);
        }

        Value? result = CallResult(callee, arguments, initial, location);
        State final = WithEntryBindings(initial, state);
        foreach (Clause clause in callee.OfKind("Ensures"))
        {
            BoolExpr guarantee = Eval(clause.Expression, final, new Frame(initial, true, result)).Condition;
            Assume(final, guarantee);
        }

        state.Path = final.Path;
        return result ?? default;
    }

    private void CheckRecursion(MethodContract callee, State state, State initial, Location location)
    {
        if (!ReferenceEquals(_method, callee))
        {
            return;
        }

        if (_measure is not { } before)
        {
            throw new VerificationFailure("ZPH1011", "A recursive call needs a decreasing measure.", location,
                "Specify Decreases on the method.");
        }

        Clause clause = callee.OfKind("Decreases").Single();
        CheckProgress(state, before, Eval(clause.Expression, initial, new Frame(initial)), location);
    }

    private Value MathIntrinsic(string name, Value[] arguments, State state, Location location)
    {
        if (arguments.Length == 0 || arguments.Any(v => v.Type is null || v.Type != arguments[0].Type))
        {
            throw new VerificationFailure("ZPH1002", $"Unsupported operands for Math.{name}.", location);
        }

        Value first = arguments[0];
        Word word = first.Word;
        BoolExpr Less(Value a, Value b) => _numbers.Binary(state, BinaryOperatorKind.LessThan, a, b, false, location).Condition;
        Value Choose(BoolExpr condition, Value yes, Value no) => _numbers.Select(condition, yes, no);

        switch (name)
        {
            case "Min" when arguments.Length == 2:
                return Choose(Less(first, arguments[1]), first, arguments[1]);
            case "Max" when arguments.Length == 2:
                return Choose(Less(first, arguments[1]), arguments[1], first);
            case "Abs" when arguments.Length == 1 && word.Signed:
                return Choose(Less(first, _numbers.Constant(0, word)), _numbers.Negate(state, first, true, location), first);
            case "Clamp" when arguments.Length == 3:
                Value low = arguments[1];
                Value high = arguments[2];
                _prover.Prove(state, Z.MkNot(Less(high, low)), "ZPH2012", "Clamp's minimum can exceed its maximum.", location);
                return Choose(Less(first, low), low, Choose(Less(high, first), high, first));
            default:
                throw new VerificationFailure("ZPH1002", $"Math.{name} has no verified model.", location);
        }
    }

    private Value Specification(IInvocationOperation call, State state, Frame frame)
    {
        switch (call.TargetMethod.Name)
        {
            case "Iteration" when !frame.InOld && state.Enumeration is { } enumeration:
                return Value.Number(enumeration.Index, Word.Int32);
            case "Result" when frame.Result is { } result && !frame.InOld &&
                SymbolEqualityComparer.Default.Equals(call.TargetMethod.TypeArguments[0], ContainingMethod(call)?.ReturnType):
                return result;
            case "Old" when frame.AllowOld && !frame.InOld:
                State original = frame.Entry.Fork(state.Path);
                Value old = Eval(call.Arguments[0].Value, original, frame with { InOld = true });
                return old.Buffer is { } view
                    ? Value.View(view with { Snapshot = view.Snapshot ?? original.Memory[view.Element] })
                    : old;
            case "ForAll" or "ForAllPairs" or "Exists":
                return Quantifier(call, state, frame);
            case "CountOf" or "Sum":
                return Aggregate(call, state, frame);
            case "Disjoint" or "AllEqual" or "PrefixEquals" or "UnchangedFrom":
                return BufferPredicate(call, Arguments(call, state, frame), state, frame);
            default:
                throw new VerificationFailure("ZPH1003", $"Invalid use of '{call.TargetMethod.Name}' in this specification.",
                    call.Syntax.GetLocation(), "Check the result type, the clause kind and the scope of Old.");
        }
    }

    private Value Aggregate(IInvocationOperation call, State state, Frame frame, BitVecExpr? prefix = null)
    {
        Value[] args = Arguments(call, state, frame);
        BufferView input = GetBuffer(args[0], call);
        if (args.Length == 1 && input.Element.Width > 32)
        {
            throw VerificationFailure.Unsupported(call, "Sum requires integral elements no wider than 32 bits.");
        }

        if (prefix != null)
        {
            _prover.Prove(state, Z.MkBVULE(prefix, input.Length), "ZPH2009",
                "The inferred aggregate prefix can exceed the specified view.", call.Syntax.GetLocation(),
                "Traverse the specified slice or give an explicit loop invariant.");
            input = input with { Length = prefix };
        }

        RequireInitialized(state, input, call.Syntax.GetLocation());
        return _prover.Aggregate(input, input.Snapshot ?? state.Memory[input.Element],
            args.Length == 1 ? null : args[1].Bits);
    }

    private static IMethodSymbol? ContainingMethod(IInvocationOperation call)
    {
        ISymbol? symbol = call.SemanticModel!.GetEnclosingSymbol(call.Syntax.SpanStart);
        while (symbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction })
        {
            symbol = symbol.ContainingSymbol;
        }

        return symbol as IMethodSymbol;
    }

    private Value BufferPredicate(IInvocationOperation call, Value[] args, State state, Frame frame)
    {
        BufferView first = GetBuffer(args[0], call);
        BitVecExpr zero = Z.MkBV(0, 32);
        switch (call.TargetMethod.Name)
        {
            case "Disjoint":
                return Value.Boolean(Disjoint(first, GetBuffer(args[1], call)));
            case "PrefixEquals":
                BufferView prefix = GetBuffer(args[1], call);
                RequireInitialized(state, first with { Length = prefix.Length }, call.Syntax.GetLocation());
                RequireInitialized(state, prefix, call.Syntax.GetLocation());
                // Match ordinary element reads, including the addition of
                // a slice offset in Int32 before widening. For a bulk update
                // instead expose both slice bases to cancel the displacement
                // in CopyTo. The length test guarantees either addressing
                // form is equivalent at every index that can affect the result.
                bool bulk = (first.Snapshot ?? state.Memory[first.Element]) is Lambda ||
                    (prefix.Snapshot ?? state.Memory[prefix.Element]) is Lambda;
                Expr At(BufferView view, BitVecExpr i) => bulk
                    ? Z.MkSelect(view.Snapshot ?? state.Memory[view.Element], Z.MkBVAdd(view.Address, Z.MkZeroExt(32, i)))
                    : Read(state, view, i);
                BoolExpr equal = EveryIndex(zero, prefix.Length, i => Z.MkEq(At(first, i), At(prefix, i)));
                _prover.TrackPredicate(equal, state, [first, prefix]);
                BoolExpr fits = bulk
                    ? Z.MkOr(Z.MkEq(prefix.Length, first.Length), Z.MkBVULT(prefix.Length, first.Length))
                    : Z.MkBVULE(prefix.Length, first.Length);
                return Value.Boolean(Z.MkAnd(fits, equal));
            case "AllEqual":
                RequireInitialized(state, first, call.Syntax.GetLocation());
                BoolExpr uniform = EveryIndex(zero, first.Length, i => Z.MkEq(Read(state, first, i), args[1].Bits));
                _prover.TrackPredicate(uniform, state, [first]);
                return Value.Boolean(uniform);
            case "UnchangedFrom" when frame.AllowOld && !frame.InOld && frame.Entry.Memory.ContainsKey(first.Element) &&
                (first.StackSlot == null || first.StackSlot.Value < frame.Entry.StackInitialization.Count):
                RequireInitialized(state, first, call.Syntax.GetLocation());
                RequireInitialized(frame.Entry, first, call.Syntax.GetLocation());
                BitVecExpr start = args[1].Bits;
                BoolExpr unchanged = EveryIndex(start, first.Length, i => Z.MkEq(Read(state, first, i), Read(frame.Entry, first, i)));
                _prover.TrackPredicate(unchanged, state,
                    [first, first with { Snapshot = first.Snapshot ?? frame.Entry.Memory[first.Element] }]);
                return Value.Boolean(Z.MkAnd(Z.MkBVULE(start, first.Length), unchanged));
            default:
                throw VerificationFailure.Unsupported(call);
        }
    }

    private Value Quantifier(IInvocationOperation call, State state, Frame frame, BitVecExpr? prefix = null)
    {
        if (call.Arguments[^1].Value is not IDelegateCreationOperation
            {
                Target: IAnonymousFunctionOperation { Body.Operations.Length: 1 } lambda
            } || lambda.Body.Operations[0] is not IReturnOperation { ReturnedValue: { } predicate } ||
            call.Arguments.Where((argument, i) => argument.Parameter?.Ordinal != i).Any())
        {
            throw VerificationFailure.Unsupported(call, $"{call.TargetMethod.Name} requires an expression lambda as its final argument.");
        }

        // Evaluate the domain and any explicit view arguments exactly once.
        // An interval binder gets the views themselves. Element binders get
        // scalar values at the corresponding positions instead.
        var views = new BufferView[call.TargetMethod.Arity];
        bool interval = call.Arguments.Length == views.Length + 3;
        bool exists = call.TargetMethod.Name == "Exists";
        BitVecExpr start = interval ? Eval(call.Arguments[0].Value, state, frame).Bits : Z.MkBV(0, 32);
        BitVecExpr? limit = interval ? Eval(call.Arguments[1].Value, state, frame).Bits : null;
        for (int i = 0; i < views.Length; i++)
        {
            views[i] = GetBuffer(Eval(call.Arguments[(interval ? 2 : 0) + i].Value, state, frame), call);
            if (!interval)
            {
                RequireInitialized(state, views[i], call.Syntax.GetLocation());
            }
        }

        if (call.TargetMethod.Name == "ForAllPairs")
        {
            // The two Int32 coordinates are independent. Pack them into one
            // bound word so proof replay uses the same single-binder rule.
            BitVecExpr pair = Z.MkBVConst(FreshName("pair"), 64);
            BitVecExpr left = Z.MkExtract(63, 32, pair);
            BitVecExpr right = Z.MkExtract(31, 0, pair);
            BoolExpr range = Z.MkAnd(Z.MkBVSGE(left, Z.MkBV(0, 32)), _prover.BeforeEnd(left, views[0].Length),
                Z.MkBVSGE(right, Z.MkBV(0, 32)), _prover.BeforeEnd(right, views[1].Length));
            BoolExpr all = Z.MkForall([pair], Z.MkImplies(range, Evaluate(range, left, right)));
            _prover.TrackPredicate(all, state, views);
            return Value.Boolean(all);
        }

        BitVecExpr end = limit ?? views[0].Length;
        bool paired = !interval && views.Length == 2;
        BoolExpr sameLength = paired ? Z.MkEq(end, views[1].Length) : Z.MkTrue();
        if (prefix != null)
        {
            // Only used for proposed traversal invariants. The candidate also
            // requires that the prefix fit both views.
            sameLength = Z.MkAnd(sameLength, Z.MkBVULE(prefix, end));
            end = prefix;
        }

        BoolExpr property = EveryIndex(start, end, index => Evaluate(
            Z.MkAnd(sameLength, Z.MkBVSGE(index, start), Z.MkBVSLT(index, end)), index));
        // Range predicates can index any part of a view, including a
        // neighbour. Report the actual index without inventing an element
        // at that position. The interval can even start below zero.
        _prover.TrackPredicate(property, state, interval ? [] : views, exists ? start : null);

        // Existential statements use the dual of a universal. This keeps
        // one binder format for symbolic execution and certificate replay.
        if (exists)
        {
            return Value.Boolean(Z.MkNot(property));
        }

        return Value.Boolean(paired || prefix != null ? Z.MkAnd(sameLength, property) : property);

        BoolExpr Evaluate(BoolExpr range, BitVecExpr index, BitVecExpr? second = null)
        {
            State body = state.Fork(range);
            State old = frame.Entry.Fork();
            int parameter = 0;
            bool indexed = lambda.Symbol.Parameters.Length > views.Length;
            if (indexed)
            {
                Bind(Value.Number(index, Word.Int32));
            }

            for (int i = 0; i < views.Length; i++)
            {
                if (i == 1 && second != null && indexed)
                {
                    Bind(Value.Number(second, Word.Int32));
                }

                BufferView view = views[i];
                Bind(interval ? Value.View(view) :
                    Value.Number(Read(state, view, i == 1 && second != null ? second : index), view.Element));
            }

            BoolExpr condition = Eval(predicate, body, frame with { Entry = old }).Condition;
            return exists ? Z.MkNot(condition) : condition;

            void Bind(Value value)
            {
                IParameterSymbol symbol = lambda.Symbol.Parameters[parameter++];
                body.Bindings[symbol] = old.Bindings[symbol] = value;
            }
        }
    }
}
