using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private Value Eval(IOperation operation, State state, Frame? frame = null)
    {
        _cancellation.ThrowIfCancellationRequested();
        Location location = operation.Syntax.GetLocation();
        if (frame == null && !state.Moved.IsEmpty && ReferencedVariable(operation) is { } symbol &&
            state.Moved.TryGetValue(symbol, out Location? moved))
        {
            throw new VerificationFailure("ZPH2016", $"'{symbol.Name}' was moved.", location,
                DiagnosticHelp.Explain("ZPH2016"), related: moved);
        }

        if (operation is IDefaultValueOperation or IObjectCreationOperation { Arguments.Length: 0 } &&
            operation.Type is INamedTypeSymbol tuple && ProductShape.Get(tuple) is { } shape)
        {
            var empty = new Value(Tuple: new TupleValue([.. shape.Fields.Select(field =>
                Word.From(field.Type) is { } word ? _numbers.Constant(0, word) : Value.Boolean(Z.MkFalse()))], tuple));
            return operation is IObjectCreationOperation { Initializer: { } init }
                ? InitializeRecord(empty, init, state, frame) : empty;
        }

        if (operation.ConstantValue.HasValue)
        {
            object? constant = operation.ConstantValue.Value;
            if (constant is null)
            {
                return operation.Type is IArrayTypeSymbol && ElementType(operation.Type) is { } element
                    ? NullArray(element, state) : default;
            }

            if (constant is bool flag)
            {
                return Value.Boolean(Z.MkBool(flag));
            }

            if (Word.From(operation.Type) is { } type)
            {
                return _numbers.Constant(constant, type);
            }
        }

        switch (operation)
        {
            case ILocalReferenceOperation local when state.Bindings.TryGetValue(local.Local, out Value value):
                return value;
            case IParameterReferenceOperation parameter when state.Bindings.TryGetValue(parameter.Parameter, out Value value):
                return value;
            case IParenthesizedOperation parentheses:
                return Eval(parentheses.Operand, state, frame);
            case IObjectCreationOperation { Initializer: null } creation when IsSpan(creation.Type):
                return ConstructSpan(creation, state, frame);
            case ITupleOperation literal:
                return TupleLiteral(literal, state, frame);
            case IDefaultValueOperation or IObjectCreationOperation { Arguments.Length: 0, Initializer: null }
                when BoundMember.Type(operation.Type) is { } type:
                return DefaultBound(type);
            case IObjectCreationOperation { Constructor: { } constructor, Initializer: null } creation
                when BoundMember.Resolve(constructor) is { } member:
                Value[] values = Arguments(creation.Arguments, state, frame);
                return ApplyBoundMember(member, null, values[0], values[1], state, location);
            case IPropertyReferenceOperation { Property.GetMethod: { } getter } property
                when BoundMember.Resolve(getter) is { } member:
                SliceBounds? instance = property.Instance == null ? null : Eval(property.Instance, state, frame).Bounds;
                return ApplyBoundMember(member, instance, default, default, state, location);
            case IRangeOperation range when BoundMember.Type(range.Type) == BoundMember.Range:
                return RangeLiteral(range, state, frame);
            case IUnaryOperation { OperatorKind: UnaryOperatorKind.Hat, IsLifted: false } fromEnd
                when BoundMember.Type(fromEnd.Type) == BoundMember.Index:
                return CreateIndex(Eval(fromEnd.Operand, state, frame), Z.MkTrue(), state, location);
            case IObjectCreationOperation { Type: INamedTypeSymbol type } creation when ProductShape.IsProduct(type):
                Value created = ConstructTuple(creation, type, state, frame);
                return creation.Initializer is { } initializer
                    ? InitializeRecord(created, initializer, state, frame) : created;
            case IWithOperation { CloneMethod: null } copy when ProductShape.Get(copy.Type) is { IsRecord: true }:
                return InitializeRecord(Eval(copy.Operand, state, frame), copy.Initializer, state, frame);
            case IPropertyReferenceOperation { Instance: { } owner } member when ProductShape.Get(owner.Type) is { IsRecord: true }:
                return Eval(owner, state, frame).Tuple!.Items[RecordIndex(member)];
            case IFieldReferenceOperation field:
                int ordinal = TupleFieldIndex(field);
                return Eval(field.Instance!, state, frame).Tuple!.Items[ordinal];
            case ITupleBinaryOperation comparison when comparison.OperatorKind is
                BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals:
                BoolExpr equal = EqualValues(Eval(comparison.LeftOperand, state, frame),
                    Eval(comparison.RightOperand, state, frame));
                return Value.Boolean(comparison.OperatorKind == BinaryOperatorKind.Equals ? equal : Z.MkNot(equal));
            case IConversionOperation conversion:
                return ConvertValue(conversion, state, frame);
            case IUnaryOperation unary when unary.OperatorMethod is null && !unary.IsLifted:
                Value argument = Eval(unary.Operand, state, frame);
                return unary.OperatorKind switch
                {
                    UnaryOperatorKind.Not when argument.Scalar is BoolExpr { IsNot: true, Args: [Quantifier quantifier] }
                        => Value.Boolean(quantifier),
                    UnaryOperatorKind.Not when argument.Scalar is BoolExpr => Value.Boolean(Z.MkNot(argument.Condition)),
                    UnaryOperatorKind.BitwiseNegation when argument.Type != null => Value.Number(Z.MkBVNot(argument.Bits), argument.Word),
                    UnaryOperatorKind.Plus when argument.Type != null => argument,
                    UnaryOperatorKind.Minus when argument.Type != null => _numbers.Negate(state, argument, unary.IsChecked, location),
                    _ => throw VerificationFailure.Unsupported(unary)
                };
            case IUtf8StringOperation:
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Add, IsLifted: false, OperatorMethod: null }
                when ElementType(operation.Type) != null:
                return Utf8Literal(operation, state, specification: frame != null);
            case IBinaryOperation
            {
                IsLifted: false, OperatorMethod: { } op,
                OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals
            } comparison
                when ProductShape.Get(op.ContainingType) is { IsRecord: true }:
                BoolExpr same = EqualValues(Eval(comparison.LeftOperand, state, frame),
                    Eval(comparison.RightOperand, state, frame));
                return Value.Boolean(comparison.OperatorKind == BinaryOperatorKind.Equals ? same : Z.MkNot(same));
            case IBinaryOperation binary when binary.OperatorMethod is null && !binary.IsLifted:
                return EvalBinary(binary, state, frame);
            case IConditionalOperation { WhenFalse: not null } conditional:
                BoolExpr test = Eval(conditional.Condition, state, frame).Condition;
                State yes = state.Fork(test);
                State no = state.Fork(Z.MkNot(test));
                Value whenTrue = Eval(conditional.WhenTrue, yes, frame);
                Value whenFalse = Eval(conditional.WhenFalse, no, frame);
                state.Path = Z.MkOr(yes.Path, no.Path);
                return SelectValue(test, whenTrue, whenFalse, location);
            case IInvocationOperation invocation:
                return Invoke(invocation, state, frame);
            case IImplicitIndexerReferenceOperation { Argument: { } range } indexer
                when BoundMember.Type(range.Type) == BoundMember.Range:
                return Range(indexer.Instance, range, operation, state, frame);
            case IArrayElementReferenceOperation { Indices: [var range] } array
                when BoundMember.Type(range.Type) == BoundMember.Range:
                return Range(array.ArrayReference, range, operation, state, frame);
            case IImplicitIndexerReferenceOperation or IArrayElementReferenceOperation or IPropertyReferenceOperation { Property.IsIndexer: true }:
                (BufferView view, BitVecExpr index) = Element(operation, state, frame);
                if (frame == null)
                {
                    CheckLoanAccess(state, view, location, write: false, index);
                }

                RequireInitialized(state, view, location, index);
                return Value.Number(Read(state, view, index), view.Element);
            case IPropertyReferenceOperation
            {
                Property:
                {
                    IsStatic: true, Name: "MaxLength",
                    ContainingType.SpecialType: SpecialType.System_Array
                }
            }:
                return _numbers.Constant(System.Array.MaxLength, Word.Int32);
            case IPropertyReferenceOperation { Instance: { } receiver } property:
                BufferView buffer = GetBuffer(Eval(receiver, state, frame), property);
                RequirePresent(state, buffer, location);
                return property.Property.Name switch
                {
                    "Length" => Value.Number(buffer.Length, Word.Int32),
                    "IsEmpty" => Value.Boolean(Z.MkEq(buffer.Length, Z.MkBV(0, 32))),
                    _ => throw VerificationFailure.Unsupported(property)
                };
            case IArrayCreationOperation allocation when frame is null:
                return Allocate(allocation, state);
            case ICollectionExpressionOperation collection when frame is null:
                return AllocateCollection(collection, state);
            case
            {
                Kind: OperationKind.None, Syntax: StackAllocArrayCreationExpressionSyntax or
                ImplicitStackAllocArrayCreationExpressionSyntax
            } when frame == null:
                return AllocateStack(operation, state);
            case IDefaultValueOperation when IsSpan(operation.Type):
                return EmptySpan(operation, state);
            case IIsPatternOperation pattern:
                return Value.Boolean(EvalPattern(pattern.Pattern, Eval(pattern.Value, state, frame), state, frame));
            case ISwitchExpressionOperation selection:
                return EvalSwitch(selection, state, frame);
            default:
                throw VerificationFailure.Unsupported(operation);
        }
    }

    private Value ConvertValue(IConversionOperation conversion, State state, Frame? frame)
    {
        if (frame == null && conversion is { Operand: IThrowOperation error, Type: { } targetType } &&
            (IsScalar(targetType) || ProductShape.IsProduct(targetType)))
        {
            // The throw has no normal value. Keep a typed placeholder so
            // that conditional and switch arms can be joined uniformly.
            CheckThrow(error, state);
            state.Path = Z.MkFalse();
            return FreshValue(targetType, "unreachable", error.Syntax.GetLocation());
        }

        Value operand = Eval(conversion.Operand, state, frame);
        // Target-typed new, default and collection expressions can have a
        // non-identity conversion even when both bound types are the same.
        if (conversion.Conversion.IsIdentity ||
            conversion.OperatorMethod == null && (operand.Tuple != null || operand.Bounds != null ||
                conversion.Operand is ICollectionExpressionOperation or IObjectCreationOperation && operand.Buffer != null) &&
            SymbolEqualityComparer.Default.Equals(conversion.Operand.Type, conversion.Type))
        {
            return operand;
        }

        if (conversion.OperatorMethod is { } method && BoundMember.Resolve(method) is { Name: "op_Implicit" })
        {
            return CreateIndex(operand, Z.MkFalse(), state, conversion.Syntax.GetLocation());
        }

        if (conversion.OperatorMethod == null && operand.Tuple is { } tuple && conversion.Type is INamedTypeSymbol target &&
            IsTuple(target))
        {
            return ConvertTuple(tuple, target, state, conversion, MethodContract.IsCheckedConversion(conversion));
        }

        if (conversion.Type?.SpecialType == SpecialType.System_Object && operand.Buffer is { IsArray: true } &&
            conversion.Parent is IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals })
        {
            return operand;
        }

        if (IsSpan(conversion.Type) && conversion.Type is INamedTypeSymbol span &&
            Word.From(span.TypeArguments[0]) is { } element &&
            (conversion.OperatorMethod is null || IsSpan(conversion.OperatorMethod.ContainingType)))
        {
            if (operand.IsNull)
            {
                return EmptySpan(conversion, state);
            }

            if (operand.Buffer is { } buffer && buffer.Element == element)
            {
                return Value.View(buffer with
                {
                    Length = buffer.Present.IsTrue ? buffer.Length :
                        (BitVecExpr)Z.MkITE(buffer.Present, buffer.Length, Z.MkBV(0, 32)),
                    Present = Z.MkTrue(),
                    IsArray = false
                });
            }
        }

        if (conversion.OperatorMethod is null && Word.From(conversion.Type) is { } word && operand.Type is not null)
        {
            return _numbers.Convert(state, operand, word, MethodContract.IsCheckedConversion(conversion),
                conversion.Syntax.GetLocation());
        }

        if (operand.IsNull && conversion.Type is IArrayTypeSymbol && ElementType(conversion.Type) is { } arrayElement)
        {
            return NullArray(arrayElement, state);
        }

        if (conversion.Type?.SpecialType == SpecialType.System_Object && conversion.Operand.Type?.IsValueType == true)
        {
            throw new VerificationFailure("ZPH2007", "Boxing can allocate managed storage.", conversion.Syntax.GetLocation());
        }

        throw VerificationFailure.Unsupported(conversion,
            $"Conversion from '{conversion.Operand.Type}' to '{conversion.Type}' is unsupported.");
    }

    private Value EvalBinary(IBinaryOperation binary, State state, Frame? frame)
    {
        Value left = Eval(binary.LeftOperand, state, frame);
        BinaryOperatorKind op = binary.OperatorKind;
        if (op is BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
        {
            BoolExpr guard = op == BinaryOperatorKind.ConditionalAnd ? left.Condition : Z.MkNot(left.Condition);
            State branch = state.Fork(guard);
            BoolExpr input = branch.Path;
            Value condition = Eval(binary.RightOperand, branch, frame);
            CapturePatternLocals(state, branch, guard);
            // A scalar condition often leaves the path unchanged. Repeating
            // the incoming path under an implication hides loop invariants
            // inside the consequent on every short-circuit expression.
            if (!ReferenceEquals(input, branch.Path))
            {
                Assume(state, Z.MkImplies(guard, branch.Path));
            }

            return _numbers.Binary(state, op, left, condition, false, binary.Syntax.GetLocation());
        }

        Value right = Eval(binary.RightOperand, state, frame);
        if (op is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals &&
            left.Buffer is { IsArray: true } first && right.Buffer is { IsArray: true } second && first.Element == second.Element)
        {
            BoolExpr equal = SameArray(first, second);
            return Value.Boolean(op == BinaryOperatorKind.Equals ? equal : Z.MkNot(equal));
        }

        if (op is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals && (left.IsNull || right.IsNull))
        {
            BufferView? view = left.Buffer ?? right.Buffer;
            BoolExpr present = view is { IsArray: true } ? view.Present : throw VerificationFailure.Unsupported(binary);
            return Value.Boolean(op == BinaryOperatorKind.Equals ? Z.MkNot(present) : present);
        }

        return _numbers.Binary(state, op, left, right, binary.IsChecked, binary.Syntax.GetLocation());
    }

    private BoolExpr EvalPattern(IPatternOperation pattern, Value input, State state, Frame? frame)
    {
        switch (pattern)
        {
            case IDiscardPatternOperation:
                return Z.MkTrue();
            case IDeclarationPatternOperation { DeclaredSymbol: ILocalSymbol local } declaration
                when (input.Scalar != null || input.Tuple != null || input.Buffer != null) &&
                     SymbolEqualityComparer.Default.Equals(declaration.InputType, local.Type):
                CheckLoanEscape(input, declaration.Syntax.GetLocation());
                state.Bindings[local] = input;
                return input.Buffer is { IsArray: true } array && !declaration.MatchesNull
                    ? array.Present : Z.MkTrue();
            case IRecursivePatternOperation recursive when input.Tuple != null:
                return MatchTuple(recursive, input, state, frame);
            case IListPatternOperation list when input.Buffer is { } buffer:
                return MatchList(list, buffer, state, frame);
            case INegatedPatternOperation negated:
                return Z.MkNot(EvalPattern(negated.Pattern, input, state, frame));
            case IConstantPatternOperation constant:
                return MatchConstant(constant.Value, input, state, frame);
            case IRelationalPatternOperation comparison:
                return _numbers.Binary(state, comparison.OperatorKind, input, Eval(comparison.Value, state, frame),
                    false, pattern.Syntax.GetLocation()).Condition;
            case IBinaryPatternOperation binary:
                BoolExpr left = EvalPattern(binary.LeftPattern, input, state, frame);
                BoolExpr right = EvalPattern(binary.RightPattern, input, state, frame);
                return binary.OperatorKind == BinaryOperatorKind.And ? Z.MkAnd(left, right) : Z.MkOr(left, right);
            default:
                throw VerificationFailure.Unsupported(pattern);
        }
    }

    private BoolExpr MatchConstant(IOperation constant, Value input, State state, Frame? frame)
    {
        Value value = Eval(constant, state, frame);
        if ((value.IsNull || value.Buffer is { Present.IsFalse: true }) && input.Buffer is { IsArray: true } view)
        {
            return Z.MkNot(view.Present);
        }

        return _numbers.Binary(state, BinaryOperatorKind.Equals, input, value, false, constant.Syntax.GetLocation()).Condition;
    }

    // Both switch forms test the guard only on a match. A false guard
    // continues to the next label, while an exceptional exit never does.
    private State SelectArm(State state, BoolExpr pattern, IOperation? guard, Frame? frame,
        ref BoolExpr remaining, out BoolExpr selected)
    {
        selected = Z.MkAnd(remaining, pattern);
        State branch = state.Fork(selected);
        remaining = Z.MkAnd(remaining, Z.MkNot(pattern));
        if (guard != null)
        {
            BoolExpr condition = Eval(guard, branch, frame).Condition;
            remaining = Z.MkOr(remaining, Z.MkAnd(branch.Path, Z.MkNot(condition)));
            selected = Z.MkAnd(selected, condition);
            Assume(branch, condition);
        }

        return branch;
    }

    private Value EvalSwitch(ISwitchExpressionOperation selection, State state, Frame? frame)
    {
        Value input = Eval(selection.Value, state, frame);
        BoolExpr remaining = Z.MkTrue();
        BoolExpr feasible = Z.MkFalse();
        Value result = default;
        foreach (ISwitchExpressionArmOperation arm in selection.Arms)
        {
            State candidate = state.Fork();
            BoolExpr pattern = EvalPattern(arm.Pattern, input, candidate, frame);
            State branch = SelectArm(candidate, pattern, arm.Guard, frame, ref remaining, out BoolExpr selected);
            Value current = Eval(arm.Value, branch, frame);
            if (current.Scalar is null && current.Tuple is null)
            {
                throw VerificationFailure.Unsupported(arm);
            }

            result = result.IsNull ? current : SelectValue(selected, current, result, arm.Syntax.GetLocation());
            feasible = Z.MkOr(feasible, branch.Path);
        }

        _prover.Prove(state, Z.MkNot(remaining), "ZPH2012", "The switch expression is not exhaustive.",
            selection.Syntax.GetLocation(), "Handle undefined enum values and unmatched cases.");
        state.Path = feasible;
        return result;
    }
}
