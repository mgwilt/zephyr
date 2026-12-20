using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private readonly Dictionary<CilType, BitVecExpr> _emptyArrays = [];

    // Array.Empty<T>() has one cached instance per closed element type.
    // An input may be that same array. A new T[0] always has a fresh identity.
    private Value EmptyArray(State state, CilType type)
    {
        Word element = CilWord(type.Element);
        EnsureMemory(state, element);
        if (!_emptyArrays.TryGetValue(type, out BitVecExpr? address))
        {
            address = Z.MkZeroExt(1, Z.MkBVConst(FreshName("empty"), 63));
            _emptyArrays.Add(type, address);
        }

        return Value.View(new BufferView(element, address, Z.MkBV(0, 32), Z.MkTrue(), true));
    }

    private Value ConstructSpan(IObjectCreationOperation creation, State state, Frame? frame)
    {
        if (creation.Constructor is not { } constructor || ElementType(creation.Type) == null)
        {
            throw VerificationFailure.Unsupported(creation);
        }

        if (constructor.Parameters.IsEmpty)
        {
            return EmptySpan(creation, state);
        }

        if (constructor.Parameters.Length is not (1 or 3) ||
            constructor.Parameters[0] is not { RefKind: RefKind.None, Type: IArrayTypeSymbol { IsSZArray: true } array } ||
            !SymbolEqualityComparer.Default.Equals(array.ElementType, constructor.ContainingType.TypeArguments[0]) ||
            constructor.Parameters.Length == 3 && (constructor.Parameters[1].Type.SpecialType != SpecialType.System_Int32 ||
                constructor.Parameters[2].Type.SpecialType != SpecialType.System_Int32))
        {
            throw VerificationFailure.Unsupported(creation, "Expected an array and optional start and length.");
        }

        Value[] args = Arguments(creation.Arguments, state, frame);
        BufferView source = GetBuffer(args[0], creation);
        return ArrayView(source, args.Length == 1 ? _numbers.Constant(0, Word.Int32) : args[1],
            args.Length == 1 ? null : args[2], state, creation.Syntax.GetLocation());
    }

    private static IOperation? ToArraySource(IInvocationOperation call)
    {
        if (call.TargetMethod is not { Name: "ToArray", ReturnType: IArrayTypeSymbol { IsSZArray: true } result } method ||
            Word.From(result.ElementType) == null)
        {
            return null;
        }

        if (IsSpan(method.ContainingType) && call.Arguments.IsEmpty && method.Arity == 0)
        {
            return call.Instance;
        }

        // Roslyn lowers [..array] to Enumerable.ToArray. Model precisely
        // the built-in array conversion, never a user-defined enumerator.
        if (method is { IsStatic: true, Arity: 1, ContainingType.ContainingAssembly.Name: "System.Linq" } &&
            method.ContainingType.ToDisplayString() == "System.Linq.Enumerable" &&
            method.ContainingType.Locations.Any(l => l.IsInMetadata) &&
            call.Arguments is [
                {
                    Value: IConversionOperation
                    {
                        OperatorMethod: null, Conversion.IsReference: true,
                        Type.OriginalDefinition.SpecialType: SpecialType.System_Collections_Generic_IEnumerable_T,
                        Operand: { Type: IArrayTypeSymbol } source
                    }
                }] && SymbolEqualityComparer.Default.Equals(result, source.Type))
        {
            return source;
        }

        return null;
    }

    private Value ToArray(State state, BufferView source, Location location)
    {
        RequirePresent(state, source, location);
        _prover.Prove(state, Z.MkBVULE(source.Length, Z.MkBV(Array.MaxLength, 32)), "ZPH2005",
            "The source may be too long for an array.", location, "Bound its length by Array.MaxLength.");
        CheckLoanAccess(state, source, location, write: false);
        RequireInitialized(state, source, location);
        return CopyArrayRange(state, source, location);
    }

    private Value AllocateCollection(ICollectionExpressionOperation collection, State state)
    {
        if (collection.Type is not IArrayTypeSymbol { IsSZArray: true } target ||
            Word.From(target.ElementType) is not { } element || collection.ConstructMethod != null ||
            collection.ChildOperations.Count != collection.Elements.Length)
        {
            throw VerificationFailure.Unsupported(collection, "Expected a one-dimensional integer array literal.");
        }

        Location location = collection.Syntax.GetLocation();
        CheckAllocation(location);
        if (collection.Elements.IsEmpty)
        {
            // The language permits reusing an empty array, but does not
            // promise that two empty collection expressions are identical.
            EnsureMemory(state, element);
            return Value.View(new BufferView(element, Z.MkBV(0, 64), Z.MkBV(0, 32), Z.MkTrue(), true,
                EmptyIdentity: Z.MkBVConst(FreshName("empty"), 64)));
        }

        // Evaluate each expression once in source order. In this subset an
        // element expression cannot mutate storage during enumeration. At most
        // Int32.MaxValue spreads of Int32.MaxValue elements fit in 64 bits.
        var items = new Value[collection.Elements.Length];
        BitVecExpr total = Z.MkBV(0, 64);
        bool hasScalar = false;
        for (int i = 0; i < items.Length; i++)
        {
            IOperation item = collection.Elements[i];
            if (item is ISpreadOperation spread)
            {
                if (!spread.ElementConversion.IsIdentity ||
                    !SymbolEqualityComparer.Default.Equals(spread.ElementType, target.ElementType) ||
                    ElementType(spread.Operand.Type) != element)
                {
                    throw VerificationFailure.Unsupported(spread,
                        "Spread an array or span of the same element type.");
                }

                items[i] = Eval(spread.Operand, state);
                BufferView view = GetBuffer(items[i], spread);
                if (items.Length == 1)
                {
                    return ToArray(state, view, location);
                }

                RequirePresent(state, view, spread.Syntax.GetLocation());
                total = Z.MkBVAdd(total, Z.MkZeroExt(32, view.Length));
            }
            else
            {
                hasScalar = true;
                items[i] = Eval(item, state);
                if (items[i].Type != element)
                {
                    throw VerificationFailure.Unsupported(item);
                }

                total = Z.MkBVAdd(total, Z.MkBV(1, 64));
            }
        }

        _prover.Prove(state, Z.MkBVULE(total, Z.MkBV(Array.MaxLength, 64)), "ZPH2005",
            "The expanded collection may exceed Array.MaxLength.", location,
            "Bound the combined length of all elements and spreads.");
        BufferView result = NewArray(state, element, Z.MkExtract(31, 0, total));
        BitVecExpr offset = Z.MkBV(0, 32);
        for (int i = 0; i < items.Length; i++)
        {
            Location site = collection.Elements[i].Syntax.GetLocation();
            if (items[i].Buffer is { } view)
            {
                Copy(state, view, result with { Offset = offset, Length = view.Length }, allowFailure: false, site);
                offset = Z.MkBVAdd(offset, view.Length);
            }
            else
            {
                Write(state, result, offset, items[i], site);
                offset = Z.MkBVAdd(offset, Z.MkBV(1, 32));
            }
        }

        return Value.View(hasScalar ? result : result with { EmptyIdentity = Z.MkBVConst(FreshName("empty"), 64) });
    }
}
