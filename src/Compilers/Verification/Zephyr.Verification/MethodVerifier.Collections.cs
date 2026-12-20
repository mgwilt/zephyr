using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private readonly Dictionary<CilType, BitVecExpr> _emptyArrays = [];
    private readonly Dictionary<int, BitVecExpr> _literalAddresses = [];
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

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
        if (ElementType(collection.Type) is not { } element || collection.ConstructMethod != null ||
            collection.ChildOperations.Count != collection.Elements.Length)
        {
            throw VerificationFailure.Unsupported(collection, "Expected a one-dimensional integer array or span literal.");
        }

        bool span = IsSpan(collection.Type);
        if (span && !collection.Elements.Any(item => item is ISpreadOperation))
        {
            return FixedSpan(collection, element, state);
        }

        // A spread can require heap storage even when the target is a span.
        // Array and span targets share the same element and length checks.
        ITypeSymbol target = span ? ((INamedTypeSymbol)collection.Type!).TypeArguments[0] :
            ((IArrayTypeSymbol)collection.Type!).ElementType;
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
                    !SymbolEqualityComparer.Default.Equals(spread.ElementType, target) ||
                    ElementType(spread.Operand.Type) != element)
                {
                    throw VerificationFailure.Unsupported(spread,
                        "Spread an array or span of the same element type.");
                }

                items[i] = Eval(spread.Operand, state);
                BufferView view = GetBuffer(items[i], spread);
                if (items.Length == 1)
                {
                    Value array = ToArray(state, view, location);
                    return span ? Value.View(array.Buffer! with { IsArray = false }) : array;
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

        if (span)
        {
            return Value.View(result with { IsArray = false });
        }

        return Value.View(hasScalar ? result : result with { EmptyIdentity = Z.MkBVConst(FreshName("empty"), 64) });
    }

    private Value Utf8Literal(IOperation expression, State state, bool specification)
    {
        if (!specification)
        {
            CheckLiteralLocation(expression);
        }

        // Roslyn exposes the decoded text of each token. Concatenation is
        // defined only for literal operands and produces a single span.
        var bytes = new List<byte>();
        var pending = new Stack<IOperation>();
        pending.Push(expression);
        while (pending.TryPop(out IOperation? part))
        {
            _cancellation.ThrowIfCancellationRequested();
            switch (part)
            {
                case IUtf8StringOperation literal:
                    try
                    {
                        bytes.AddRange(s_utf8.GetBytes(literal.Value));
                    }
                    catch (EncoderFallbackException)
                    {
                        throw VerificationFailure.Unsupported(part, "A UTF-8 literal must contain valid Unicode text.");
                    }

                    break;
                case IBinaryOperation { OperatorKind: BinaryOperatorKind.Add, IsLifted: false, OperatorMethod: null } add:
                    pending.Push(add.RightOperand);
                    pending.Push(add.LeftOperand);
                    break;
                case IParenthesizedOperation parentheses:
                    pending.Push(parentheses.Operand);
                    break;
                default:
                    throw VerificationFailure.Unsupported(part, "Expected only UTF-8 literals in a concatenation.");
            }
        }

        var element = new Word(8, false);
        BitVecExpr length = Z.MkBV(bytes.Count, 32);
        if (specification)
        {
            // An erased expression has no corresponding allocation in CIL.
            // Keep its bytes in a snapshot, without changing memory or
            // consuming a stack slot. As for an executable literal, do not
            // assume its observable address is unique.
            ArrayExpr contents = Z.MkConstArray(Z.MkBitVecSort(64), Z.MkBV(0, 8));
            for (int i = 0; i < bytes.Count; i++)
            {
                _cancellation.ThrowIfCancellationRequested();
                contents = Z.MkStore(contents, Z.MkBV(i, 64), Z.MkBV(bytes[i], 8));
            }

            BitVecExpr address = Z.MkZeroExt(2, Z.MkBVConst(FreshName("literal.base"), 62));
            return Value.View(new BufferView(element, Z.MkBV(0, 64), length, Z.MkTrue(), false, contents,
                LiteralBase: address, LiteralCount: bytes.Count));
        }

        Location location = expression.Syntax.GetLocation();
        BufferView view = StackBuffer(state, element, length, location);
        State contentsState = LiteralState(state, element);
        for (int i = 0; i < bytes.Count; i++)
        {
            _cancellation.ThrowIfCancellationRequested();
            Write(contentsState, view, Z.MkBV(i, 32), Value.Number(Z.MkBV(bytes[i], 8), element), location);
        }

        return Value.View(SealLiteral(state, view, contentsState));
    }

    private static void CheckLiteralLocation(IOperation expression)
    {
        if (expression.Syntax.Ancestors().Any(s => s is ForStatementSyntax or CommonForEachStatementSyntax or
            WhileStatementSyntax or DoStatementSyntax))
        {
            throw VerificationFailure.Unsupported(expression, "Initialize a fixed span outside the loop.");
        }
    }

    private Value FixedSpan(ICollectionExpressionOperation collection, Word element, State state)
    {
        if (collection.Elements.IsEmpty)
        {
            return EmptySpan(collection, state);
        }

        CheckLiteralLocation(collection);
        BufferView view = StackBuffer(state, element, Z.MkBV(collection.Elements.Length, 32), collection.Syntax.GetLocation());
        bool literal = collection.Type!.Name == "ReadOnlySpan" && collection.Elements.All(item => item.ConstantValue.HasValue);
        State initializer = literal ? LiteralState(state, element) : state;
        if (!literal && collection.Elements.Length > 1)
        {
            // Start from a default inline array, as initobj does. The
            // element writes cover every cell before the view is exposed.
            Fill(state, view, Z.MkBV(0, element.Width), collection.Syntax.GetLocation());
        }

        for (int i = 0; i < collection.Elements.Length; i++)
        {
            IOperation item = collection.Elements[i];
            Write(initializer, view, Z.MkBV(i, 32), Eval(item, state), item.Syntax.GetLocation());
        }

        return Value.View(literal ? SealLiteral(state, view, initializer) : view);
    }

    // The initializer writes only its own fresh cells. Build it in an
    // independent store so subsequent reads through caller pointers never
    // need to distinguish those pointers from every literal byte.
    private State LiteralState(State state, Word element)
    {
        State initializer = state.Fork();
        initializer.Memory[element] = Z.MkConstArray(Z.MkBitVecSort(64), Z.MkBV(0, element.Width));
        return initializer;
    }

    // The compiler can pool identical read-only literals. A caller can
    // already have a read-only view into the same data. Keep the known
    // bytes in private immutable storage, but allow their observable
    // addresses to overlap each other and the caller's buffers. Two high
    // zero bits leave room for the full length without wrapping.
    private BufferView SealLiteral(State state, BufferView view, State initializer)
    {
        int slot = view.StackSlot!.Value;
        if (!_literalAddresses.TryGetValue(slot, out BitVecExpr? address))
        {
            address = Z.MkZeroExt(2, Z.MkBVConst(FreshName("literal.base"), 62));
            _literalAddresses.Add(slot, address);
        }

        int? count = view.Length.Simplify() is BitVecNum { UInt64: <= int.MaxValue } size ? size.Int : null;
        BufferView literal = view with { LiteralBase = address, LiteralCount = count, Snapshot = initializer.Memory[view.Element] };
        state.StackInitialization[slot] = initializer.StackInitialization[slot];
        state.Allocations[state.Allocations.IndexOf(view)] = literal;
        return literal;
    }
}
