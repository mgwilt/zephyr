using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private static bool IsTuple(ITypeSymbol? type) => MethodContract.IsPrimitiveTuple(type);

    internal static int TupleFieldIndex(IFieldReferenceOperation field)
    {
        if (field.Instance?.Type is INamedTypeSymbol type && IsTuple(type))
        {
            IFieldSymbol expected = field.Field.CorrespondingTupleField ?? field.Field;
            for (int i = 0; i < type.TupleElements.Length; i++)
            {
                IFieldSymbol member = type.TupleElements[i];
                if (SymbolEqualityComparer.Default.Equals(member.CorrespondingTupleField ?? member, expected))
                {
                    return i;
                }
            }
        }

        throw VerificationFailure.Unsupported(field, "Expected a field of a flat tuple of booleans or integers.");
    }

    private Value TupleLiteral(ITupleOperation operation, State state, Frame? frame)
    {
        if (operation.Type is not INamedTypeSymbol type || !IsTuple(type))
        {
            throw VerificationFailure.Unsupported(operation, "Use a flat tuple of two to seven booleans or integers.");
        }

        var items = ImmutableArray.CreateBuilder<Value>(operation.Elements.Length);
        foreach (IOperation element in operation.Elements)
        {
            items.Add(Eval(element, state, frame));
        }

        return new Value(Tuple: new TupleValue(items.MoveToImmutable(), type));
    }

    private Value ConstructTuple(IObjectCreationOperation creation, INamedTypeSymbol type, State state, Frame? frame)
    {
        if (creation.Arguments.Length != ProductShape.Get(type)!.Fields.Length)
        {
            throw VerificationFailure.Unsupported(creation);
        }

        var fields = new Value[creation.Arguments.Length];
        foreach (IArgumentOperation argument in creation.Arguments)
        {
            fields[argument.Parameter!.Ordinal] = Eval(argument.Value, state, frame);
        }

        return new Value(Tuple: new TupleValue([.. fields], type));
    }

    private BoolExpr MatchTuple(IRecursivePatternOperation pattern, Value input, State state, Frame? frame)
    {
        TupleValue tuple = input.Tuple!;
        if (!ProductShape.IsProduct(pattern.InputType) ||
            pattern.DeconstructSymbol != null && !IsRecordDeconstructor(pattern.DeconstructSymbol, pattern.InputType) ||
            !SymbolEqualityComparer.Default.Equals(pattern.InputType, pattern.MatchedType) ||
            !pattern.DeconstructionSubpatterns.IsEmpty && pattern.DeconstructionSubpatterns.Length != tuple.Items.Length)
        {
            throw VerificationFailure.Unsupported(pattern);
        }

        BoolExpr matches = Z.MkTrue();
        for (int i = 0; i < pattern.DeconstructionSubpatterns.Length; i++)
        {
            matches = Z.MkAnd(matches, EvalPattern(pattern.DeconstructionSubpatterns[i], tuple.Items[i], state, frame));
        }

        foreach (IPropertySubpatternOperation test in pattern.PropertySubpatterns)
        {
            int index = test.Member switch
            {
                IFieldReferenceOperation field => TupleFieldIndex(field),
                IPropertyReferenceOperation property => RecordIndex(property),
                _ => throw VerificationFailure.Unsupported(test)
            };

            matches = Z.MkAnd(matches, EvalPattern(test.Pattern, tuple.Items[index], state, frame));
        }

        if (pattern.DeclaredSymbol is ILocalSymbol local)
        {
            state.Bindings[local] = input;
        }

        return matches;
    }

    private Value ConvertTuple(TupleValue tuple, INamedTypeSymbol target, State state, IOperation operation,
        bool isChecked)
    {
        if (!IsTuple(target) || target.TupleElements.Length != tuple.Items.Length)
        {
            throw VerificationFailure.Unsupported(operation);
        }

        var fields = ImmutableArray.CreateBuilder<Value>(tuple.Items.Length);
        for (int i = 0; i < tuple.Items.Length; i++)
        {
            Value item = tuple.Items[i];
            ITypeSymbol type = target.TupleElements[i].Type;
            if (Word.From(type) is { } word && item.Type != null)
            {
                fields.Add(_numbers.Convert(state, item, word, isChecked, operation.Syntax.GetLocation()));
            }
            else if (type.SpecialType == SpecialType.System_Boolean && item.Scalar is BoolExpr)
            {
                fields.Add(item);
            }
            else
            {
                throw VerificationFailure.Unsupported(operation);
            }
        }

        return new Value(Tuple: new TupleValue(fields.MoveToImmutable(), target));
    }

    private void Deconstruct(IDeconstructionAssignmentOperation operation, State state)
    {
        // Use variables, their tuple fields and discards. Their addresses
        // have no side effects and remain stable across the assignment.
        // Evaluate the entire RHS and its conversions before the first write.
        static IOperation Unwrap(IOperation target) =>
            target is IDeclarationExpressionOperation declaration ? declaration.Expression : target;

        if (Unwrap(operation.Target) is not ITupleOperation targets || operation.Type is not INamedTypeSymbol type ||
            !IsTuple(type) || targets.Elements.Length != type.TupleElements.Length ||
            targets.Elements.Select(Unwrap).Any(t => t is not (ILocalReferenceOperation or
                IParameterReferenceOperation or IDiscardOperation or
                IFieldReferenceOperation { Instance: ILocalReferenceOperation or IParameterReferenceOperation })) ||
            Eval(operation.Value, state).Tuple is not { } right)
        {
            throw VerificationFailure.Unsupported(operation, "Deconstruct a flat tuple into variables, tuple fields or discards.");
        }

        // Implicit deconstruction conversions between these primitive types
        // preserve the mathematical value. Explicit casts occur on the RHS.
        TupleValue converted = ConvertTuple(right, type, state, operation, isChecked: true).Tuple!;
        for (int i = 0; i < targets.Elements.Length; i++)
        {
            IOperation target = Unwrap(targets.Elements[i]);
            if (target is not IDiscardOperation)
            {
                Assign(target, state, _ => converted.Items[i], readsTarget: false);
            }
        }
    }

    private void AssignTupleField(IFieldReferenceOperation field, State state, System.Func<Value, Value> expression)
    {
        int index = TupleFieldIndex(field);
        if (ReferencedVariable(field.Instance!) is not { } variable ||
            !state.Bindings.TryGetValue(variable, out Value receiver) || receiver.Tuple is not { } tuple)
        {
            throw VerificationFailure.Unsupported(field, "Write fields of an initialized tuple variable.");
        }

        Value item = expression(tuple.Items[index]);
        state.Bindings[variable] = new Value(Tuple: tuple with { Items = tuple.Items.SetItem(index, item) });
    }

    private BoolExpr EqualValues(Value left, Value right)
    {
        if (left.Tuple is { } first && right.Tuple is { } second && first.Items.Length == second.Items.Length)
        {
            return Z.MkAnd(first.Items.Zip(second.Items, EqualValues).ToArray());
        }

        if (left.Scalar != null && right.Scalar != null && left.Type == right.Type)
        {
            return Z.MkEq(left.Scalar, right.Scalar);
        }

        throw new VerificationFailure("ZPH1002", "Equality requires matching scalar or tuple elements.", _method.Location);
    }

    private Value SelectValue(BoolExpr test, Value whenTrue, Value whenFalse, Location location)
    {
        if (whenTrue.Bounds is { } a && whenFalse.Bounds is { } b && (a.End == null) == (b.End == null))
        {
            SliceIndex Select(SliceIndex x, SliceIndex y) => new((BitVecExpr)Z.MkITE(test, x.Distance, y.Distance),
                (BoolExpr)Z.MkITE(test, x.FromEnd, y.FromEnd));
            return new Value(Bounds: new SliceBounds(Select(a.Start, b.Start), a.End == null ? null : Select(a.End, b.End!)));
        }

        if (whenTrue.Tuple is { } first && whenFalse.Tuple is { } second && first.Items.Length == second.Items.Length)
        {
            return new Value(Tuple: first with
            {
                Items = [.. first.Items.Zip(second.Items, (a, b) => SelectValue(test, a, b, location))]
            });
        }

        if (whenTrue.Scalar != null && whenFalse.Scalar != null && whenTrue.Type == whenFalse.Type)
        {
            return _numbers.Select(test, whenTrue, whenFalse);
        }

        throw new VerificationFailure("ZPH1002", "Expected matching scalar or tuple alternatives.", location);
    }
}
