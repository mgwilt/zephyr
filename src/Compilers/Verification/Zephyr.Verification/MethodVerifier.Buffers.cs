using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private static bool IsSpan(ITypeSymbol? type) =>
        type is INamedTypeSymbol { Arity: 1, Name: "Span" or "ReadOnlySpan" } named &&
        named.ContainingNamespace.ToDisplayString() == "System" &&
        MethodContract.IsFrameworkType(named);

    private static Word? ElementType(ITypeSymbol? type) => type switch
    {
        IArrayTypeSymbol { Rank: 1, IsSZArray: true } array => Word.From(array.ElementType),
        INamedTypeSymbol span when IsSpan(span) => Word.From(span.TypeArguments[0]),
        _ => null
    };

    private Value CreateInput(IParameterSymbol parameter)
    {
        if (ElementType(parameter.Type) is not { } element)
        {
            return FreshValue(parameter.Type, parameter.Name, parameter.Locations[0]);
        }

        EnsureMemory(_entry, element);
        bool array = parameter.Type is IArrayTypeSymbol;
        BitVecExpr address = Z.MkBVConst(FreshName(parameter.Name + ".base"), 64);
        BitVecExpr length = Z.MkBVConst(FreshName(parameter.Name + ".length"), 32);
        BoolExpr present = array ? Z.MkBoolConst(FreshName(parameter.Name + ".present")) : Z.MkTrue();
        var view = new BufferView(element, address, length, present, array);
        Assume(_entry, Z.MkBVSGE(length, Z.MkBV(0, 32)));
        // Addresses are abstract element positions. The upper half is reserved for fresh allocations.
        Assume(_entry, Z.MkBVULT(End(view), Z.MkBV(1UL << 63, 64)));
        Assume(_entry, Z.MkBVULT(address, Z.MkBV(1UL << 63, 64)));
        if (array)
        {
            Assume(_entry, Z.MkBVULE(length, Z.MkBV(Array.MaxLength, 32)));
            Assume(_entry, Z.MkImplies(Z.MkNot(present), Z.MkEq(length, Z.MkBV(0, 32))));
            foreach (BufferView other in _arrays.Where(a => a.Element == element))
            {
                BoolExpr same = Z.MkAnd(Z.MkEq(address, other.Address), Z.MkEq(length, other.Length));
                Assume(_entry, Z.MkOr(same, Disjoint(view, other)));
            }

            _arrays.Add(view);
        }

        return Value.View(view);
    }

    private ArrayExpr FreshMemory(Word element) =>
        Z.MkArrayConst(FreshName("memory"), Z.MkBitVecSort(64), Z.MkBitVecSort(element.Width));

    private void EnsureMemory(State state, Word element)
    {
        if (!state.Memory.ContainsKey(element))
        {
            // A type used only by private buffers may first appear after
            // the entry state fork. Both executions start from the same
            // arbitrary store, even when there is no parameter of this type.
            if (!_initialMemory.TryGetValue(element, out ArrayExpr? initial))
            {
                initial = FreshMemory(element);
                _initialMemory.Add(element, initial);
            }

            state.Memory.Add(element, initial);
        }
    }

    private Value EmptySpan(IOperation operation, State state)
    {
        Word element = ElementType(operation.Type) ?? throw VerificationFailure.Unsupported(operation);
        EnsureMemory(state, element);
        return Value.View(new BufferView(element, Z.MkBV(0, 64), Z.MkBV(0, 32), Z.MkTrue(), false));
    }

    private Value NullArray(Word element, State state)
    {
        EnsureMemory(state, element);
        return Value.View(new BufferView(element, Z.MkBV(0, 64), Z.MkBV(0, 32), Z.MkFalse(), true));
    }

    private BoolExpr SameArray(BufferView first, BufferView second)
    {
        // A nonempty managed array has a stable base address. Empty inputs may
        // share an identity, but there are no elements on which to test overlap.
        BoolExpr identity = (BoolExpr)Z.MkITE(Z.MkEq(first.Length, Z.MkBV(0, 32)),
            Z.MkEq(first.EmptyIdentity ?? first.Address, second.EmptyIdentity ?? second.Address),
            Z.MkEq(first.Address, second.Address));
        return Z.MkOr(Z.MkAnd(Z.MkNot(first.Present), Z.MkNot(second.Present)),
            Z.MkAnd(first.Present, second.Present, Z.MkEq(first.Length, second.Length), identity));
    }

    private static BufferView GetBuffer(Value value, IOperation operation) =>
        value.Buffer ?? throw VerificationFailure.Unsupported(operation, "Expected an integer span or one-dimensional array.");

    private BitVecExpr Address(BufferView buffer, BitVecExpr index) =>
        Z.MkBVAdd(buffer.Base, Z.MkZeroExt(32, buffer.Relative(index)));

    private BitVecExpr End(BufferView buffer) => Address(buffer, buffer.Length);

    private BoolExpr Disjoint(BufferView first, BufferView second)
    {
        if (first.LiteralBase != null)
        {
            first = first with { Base = first.LiteralBase };
        }

        if (second.LiteralBase != null)
        {
            second = second with { Base = second.LiteralBase };
        }

        BitVecExpr zero = Z.MkBV(0, 32);
        BoolExpr empty = Z.MkOr(Z.MkEq(first.Length, zero), Z.MkEq(second.Length, zero));
        if (first.Base.Equals(second.Base))
        {
            // Every offset plus length fits in its parent (at most Int32.MaxValue).
            // Compare relative endpoints without introducing 64-bit base carries.
            return Z.MkOr(empty, Z.MkBVULE(first.Relative(first.Length), second.Offset ?? zero),
                Z.MkBVULE(second.Relative(second.Length), first.Offset ?? zero));
        }

        // Two one-element views overlap exactly when their addresses agree.
        // Stating this case explicitly also lets the solver match the reads
        // without deriving address equality from two 64-bit inequalities.
        BitVecExpr one = Z.MkBV(1, 32);
        BoolExpr singletons = Z.MkAnd(Z.MkEq(first.Length, one), Z.MkEq(second.Length, one));
        return (BoolExpr)Z.MkITE(singletons, Z.MkNot(Z.MkEq(first.Address, second.Address)),
            Z.MkOr(empty, Z.MkBVULE(End(first), second.Address), Z.MkBVULE(End(second), first.Address)));
    }

    private void CheckExclusive(MethodContract method, State entry, Location? callSite, string failureCode = "ZPH2013")
    {
        static ITypeSymbol? ElementSymbol(ITypeSymbol type) => type switch
        {
            IArrayTypeSymbol array => array.ElementType,
            INamedTypeSymbol span when IsSpan(span) => span.TypeArguments[0],
            _ => null
        };

        foreach (IParameterSymbol parameter in method.ExclusiveParameters)
        {
            Location location = parameter.Locations[0];
            if (method.Pure || parameter.Type.Name == "ReadOnlySpan" ||
                entry.Bindings[parameter].Buffer is not { } region)
            {
                throw new VerificationFailure("ZPH2011", "Exclusive requires a writable array or span on a non-pure method.", location);
            }

            if (callSite == null)
            {
                _writes.Add(region);
            }

            foreach (IParameterSymbol other in method.Symbol.Parameters)
            {
                if (other.Ordinal == parameter.Ordinal || entry.Bindings[other].Buffer is not { } second ||
                    other.Ordinal < parameter.Ordinal && MethodContract.IsExclusive(other))
                {
                    continue;
                }

                if (!SymbolEqualityComparer.Default.Equals(ElementSymbol(parameter.Type), ElementSymbol(other.Type)))
                {
                    throw new VerificationFailure("ZPH1002", "Exclusive buffers require a single element type.", location,
                        "Move type reinterpretations outside the verified boundary.");
                }

                BoolExpr separate = Disjoint(region, second);
                if (callSite == null)
                {
                    Assume(entry, separate);
                }
                else
                {
                    _prover.Prove(entry, separate, failureCode,
                        $"Exclusive parameter '{parameter.Name}' may overlap '{other.Name}'.", callSite,
                        "Split the storage into disjoint slices or establish a separation precondition.", location);
                }
            }
        }
    }

    private BitVecExpr Read(State state, BufferView buffer, BitVecExpr index) =>
        (BitVecExpr)Z.MkSelect(buffer.Snapshot ?? state.Memory[buffer.Element], Address(buffer, index));

    private void RequirePresent(State state, BufferView buffer, Location location)
    {
        if (buffer.IsArray)
        {
            _prover.Prove(state, buffer.Present, "ZPH2006", "An array may be null.", location,
                "Guard against null or require a non-null array. Nullable annotations alone do not enforce that precondition.");
        }
    }

    private static (IOperation Receiver, IOperation Offset)? ElementParts(IOperation operation) =>
        operation switch
        {
            IArrayElementReferenceOperation { Indices.Length: 1 } array => (array.ArrayReference, array.Indices[0]),
            IImplicitIndexerReferenceOperation indexer when IsSpan(indexer.Instance.Type) || indexer.Instance.Type is IArrayTypeSymbol
                => (indexer.Instance, indexer.Argument),
            IPropertyReferenceOperation { Property.IsIndexer: true, Instance: { } instance, Arguments.Length: 1 } property
                when IsSpan(instance.Type) => (instance, property.Arguments[0].Value),
            _ => null
        };

    private (BufferView Buffer, BitVecExpr Index) Element(IOperation operation, State state, Frame? frame)
    {
        (IOperation receiver, IOperation offset) = ElementParts(operation) ?? throw VerificationFailure.Unsupported(operation);

        BufferView buffer = GetBuffer(Eval(receiver, state, frame), operation);
        Value index = Index(offset, buffer, state, frame);
        if (index.Type is not { Width: 32 })
        {
            throw VerificationFailure.Unsupported(offset, "Expected a 32-bit index.");
        }

        CheckIndex(state, buffer, index, offset.Syntax.GetLocation());
        return (buffer, index.Bits);
    }

    private void CheckIndex(State state, BufferView buffer, Value index, Location location)
    {
        RequirePresent(state, buffer, location);
        _prover.Track("$index", index);
        _prover.Track("$length", Value.Number(buffer.Length, Word.Int32));
        _prover.Prove(state, Z.MkBVULT(index.Bits, buffer.Length), "ZPH2005",
            "This index may be outside the buffer.", location,
            "Prove 0 <= index && index < buffer.Length. The upper bound is exclusive.");
        _prover.Untrack("$index");
        _prover.Untrack("$length");
        _prover.ObserveIndex(index.Bits);
    }

    private Value Index(IOperation operation, BufferView buffer, State state, Frame? frame)
    {
        // A negative Index argument cannot slip past the unsigned bounds check.
        // Length is a nonnegative Int32, so Length - negative is larger than Length
        // when interpreted as an unsigned offset, even on signed overflow.
        if (operation is IUnaryOperation { OperatorKind: UnaryOperatorKind.Hat } fromEnd)
        {
            Value distance = Eval(fromEnd.Operand, state, frame);
            return Value.Number(Z.MkBVSub(buffer.Length, distance.Bits), Word.Int32);
        }

        if (operation is IConversionOperation { Operand.Type.SpecialType: SpecialType.System_Int32 } conversion &&
            conversion.Type?.ToDisplayString() == "System.Index" && MethodContract.IsFrameworkType(conversion.Type))
        {
            return Eval(conversion.Operand, state, frame);
        }

        Value value = Eval(operation, state, frame);
        return value.Bounds is { End: null } index ? IndexOffset(index.Start, buffer.Length) : value;
    }

    private Value Range(IOperation receiver, IOperation range, IOperation operation, State state, Frame? frame)
    {
        if (!IsSpan(receiver.Type) && receiver.Type is not IArrayTypeSymbol)
        {
            throw VerificationFailure.Unsupported(operation);
        }

        BufferView buffer = GetBuffer(Eval(receiver, state, frame), operation);
        Value first;
        Value end;
        if (range is IRangeOperation literal)
        {
            first = literal.LeftOperand == null ? _numbers.Constant(0, Word.Int32) : Index(literal.LeftOperand, buffer, state, frame);
            end = literal.RightOperand == null ? Value.Number(buffer.Length, Word.Int32) : Index(literal.RightOperand, buffer, state, frame);
        }
        else if (Eval(range, state, frame).Bounds is { End: not null } bounds)
        {
            first = IndexOffset(bounds.Start, buffer.Length);
            end = IndexOffset(bounds.End, buffer.Length);
        }
        else
        {
            throw VerificationFailure.Unsupported(range);
        }

        Location location = operation.Syntax.GetLocation();
        RequirePresent(state, buffer, location);
        Value count = RangeLength(first, end, buffer.Length, state, location);
        Value view = SliceView(buffer, first.Bits, count.Bits);
        if (!buffer.IsArray)
        {
            return view;
        }

        if (frame != null)
        {
            throw VerificationFailure.Unsupported(operation, "Array ranges allocate. Use AsSpan before slicing in a specification.");
        }

        CheckLoanAccess(state, view.Buffer!, operation.Syntax.GetLocation(), write: false);
        return CopyArrayRange(state, view.Buffer!, operation.Syntax.GetLocation());
    }

    // Array ranges and captured array slices copy the source. A span
    // range, even one taken over the same array, shares its storage.
    private Value CopyArrayRange(State state, BufferView source, Location location)
    {
        CheckAllocation(location);
        BufferView copy = NewArray(state, source.Element, source.Length);
        BitVecExpr address = Z.MkBVConst(FreshName("copy"), 64);
        BitVecExpr from = Z.MkBVAdd(source.Address, Z.MkBVSub(address, copy.Address));
        ArrayExpr memory = state.Memory[source.Element];
        ReplaceRegion(state, copy, Z.MkLambda([address], Z.MkSelect(memory, from)));
        // A runtime may reuse an empty array for a zero-length range.
        return Value.View(copy with { EmptyIdentity = Z.MkBVConst(FreshName("empty"), 64) });
    }

    private Value Slice(BufferView buffer, Value[] arguments, State state, IOperation operation)
    {
        if (arguments.Length is not (1 or 2) || arguments.Any(a => a.Type != Word.Int32))
        {
            throw VerificationFailure.Unsupported(operation);
        }

        return Slice(buffer, arguments, state, operation.Syntax.GetLocation());
    }

    private Value Slice(BufferView buffer, Value[] arguments, State state, Location location)
    {
        BitVecExpr start = arguments[0].Bits;
        BitVecExpr remaining = Z.MkBVSub(buffer.Length, start);
        BitVecExpr length = arguments.Length == 1 ? remaining : arguments[1].Bits;
        BoolExpr valid = Z.MkAnd(Z.MkBVULE(start, buffer.Length), Z.MkBVULE(length, remaining));
        _prover.Prove(state, valid, "ZPH2005", "The slice may exceed its backing storage.", location,
            "Check start against Length, then check count against Length - start.");
        return SliceView(buffer, start, length);
    }

    private Value SliceView(BufferView buffer, BitVecExpr start, BitVecExpr length) =>
        Value.View(buffer with { Offset = buffer.Relative(start), Length = length, IsArray = false, Present = Z.MkTrue() });

    private void RequireWritable(State state, BufferView region, Location location)
    {
        if (region.LiteralBase != null)
        {
            throw new VerificationFailure("ZPH2011", "A read-only literal cannot be modified.", location);
        }

        CheckLoanAccess(state, region, location, write: true);
        BoolExpr allowed = Z.AnyOf(_writes.Where(b => b.Element == region.Element).Select(Contains));
        BoolExpr local = Z.MkBVUGE(region.Base, Z.MkBV(1UL << 63, 64));
        _prover.Prove(state, Z.MkOr(local, allowed, Z.MkEq(region.Length, Z.MkBV(0, 32))),
            "ZPH2011", "This write can modify storage outside the declared write set.", location,
            "Declare Modifies on the destination or restrict the write to an already permitted slice.");

        BoolExpr Contains(BufferView permission)
        {
            if (!permission.Base.Equals(region.Base))
            {
                return Z.MkAnd(Z.MkBVUGE(region.Address, permission.Address), Z.MkBVULE(End(region), End(permission)));
            }

            BitVecExpr zero = Z.MkBV(0, 32);
            return Z.MkAnd(Z.MkBVUGE(region.Offset ?? zero, permission.Offset ?? zero),
                Z.MkBVULE(region.Relative(region.Length), permission.Relative(permission.Length)));
        }
    }

    private void Write(State state, BufferView view, BitVecExpr index, Value value, Location location)
    {
        if (value.Type != view.Element || view.Snapshot != null)
        {
            throw new VerificationFailure("ZPH1002", "Unsupported store to a buffer.", location);
        }

        BitVecExpr at = Address(view, index);
        BufferView cell = view with { Offset = view.Relative(index), Length = Z.MkBV(1, 32) };
        RequireWritable(state, cell, location);
        MarkInitialized(state, cell);
        // An initializer writes many distinct cells in private storage.
        // A store chain avoids a nested lambda for each element, especially
        // when several spreads copy the resulting table into another view.
        if (view.Base is BitVecNum)
        {
            state.Memory[view.Element] = Z.MkStore(state.Memory[view.Element], at, value.Bits);
            return;
        }

        // Keep stores and region updates in the same form, so a read of a recent
        // write reduces to a direct address comparison during simplification.
        BitVecExpr address = Z.MkBVConst(FreshName("write"), 64);
        state.Memory[view.Element] = Z.MkLambda([address], Z.MkITE(
            Z.MkEq(address, at), value.Bits, Z.MkSelect(state.Memory[view.Element], address)));
    }

    // A fixed-width transfer has one permission check and one store update.
    // Use the same absolute byte positions as scalar writes. This lets the
    // solver compare an optimized word store with its hand-written expansion
    // without solving for the address of the containing allocation.
    private void WriteBytes(State state, BufferView view, ReadOnlySpan<BitVecExpr> bytes,
        Location location, BoolExpr? enabled = null)
    {
        BitVecExpr length = Z.MkBV(bytes.Length, 32);
        BufferView region = view with
        {
            Length = enabled == null ? length : (BitVecExpr)Z.MkITE(enabled, length, Z.MkBV(0, 32))
        };
        RequireWritable(state, region, location);
        MarkInitialized(state, region);
        BitVecExpr address = Z.MkBVConst(FreshName("write"), 64);
        Expr previous = Z.MkSelect(state.Memory[view.Element], address);
        Expr value = previous;
        for (int i = 0; i < bytes.Length; i++)
        {
            BitVecExpr at = Address(view, Z.MkBV(i, 32));
            value = Z.MkITE(Z.MkEq(address, at), bytes[i], value);
        }

        state.Memory[view.Element] = Z.MkLambda([address],
            enabled == null ? value : Z.MkITE(enabled, value, previous));
    }

    private void CheckAllocation(Location location)
    {
        if (_method.NoAlloc)
        {
            throw new VerificationFailure("ZPH2007", "Array allocation violates NoAlloc.", location,
                "Take a caller-owned span or return a scalar.");
        }
    }

    private Value Allocate(IArrayCreationOperation operation, State state)
    {
        Location location = operation.Syntax.GetLocation();
        CheckAllocation(location);
        if (operation.DimensionSizes.Length != 1 || ElementType(operation.Type) is not { } element ||
            Word.From(operation.DimensionSizes[0].Type) is not { Width: 32 })
        {
            throw VerificationFailure.Unsupported(operation);
        }

        Value dimension = Eval(operation.DimensionSizes[0], state);
        Value array = ZeroArray(state, element, dimension.Bits, location);
        if (operation.Initializer is { } initializer)
        {
            _prover.Prove(state, Z.MkEq(dimension.Bits, Z.MkBV(initializer.ElementValues.Length, 32)),
                "ZPH2005", "The array size must match its initializer.", location);
            for (int i = 0; i < initializer.ElementValues.Length; i++)
            {
                IOperation item = initializer.ElementValues[i];
                Write(state, array.Buffer!, Z.MkBV(i, 32), Eval(item, state), item.Syntax.GetLocation());
            }
        }

        return array;
    }

    private Value ZeroArray(State state, Word element, BitVecExpr length, Location location)
    {
        _prover.Prove(state, Z.MkBVULE(length, Z.MkBV(Array.MaxLength, 32)), "ZPH2005",
            "Array length may be negative or exceed Array.MaxLength.", location,
            "Prove that the element count is between zero and Array.MaxLength.");
        BufferView buffer = NewArray(state, element, length);
        ReplaceRegion(state, buffer, Z.MkConstArray(Z.MkBitVecSort(64), Z.MkBV(0, element.Width)));
        return Value.View(buffer);
    }

    private BufferView NewArray(State state, Word element, BitVecExpr length)
    {
        EnsureMemory(state, element);
        // Give corresponding source and CIL allocations the same abstract
        // slot. Caller storage is below 2^63 and stack slots start at 3*2^62.
        // The contents and lengths must also agree at every loop boundary.
        int slot = state.Allocations.Count - state.StackInitialization.Count;
        BitVecExpr address = Z.MkBV((1UL << 63) + ((ulong)slot << 32), 64);
        var buffer = new BufferView(element, address, length, Z.MkTrue(), true);
        state.Allocations.Add(buffer);
        return buffer;
    }

    private void ReplaceRegion(State state, BufferView view, ArrayExpr replacement, BoolExpr? enabled = null)
    {
        // The index occurs only under this lambda. Keep the binder name
        // stable so a store chain over identical region updates has the
        // same representation in both executions.
        BitVecExpr i = Z.MkBVConst("proof.region.address", 64);
        // Every view lies within one non-wrapping allocation. Compare both
        // endpoints relative to its base. Offsets and lengths compose in
        // Int32, but keep all 64 bits of a possibly unrelated address.
        BitVecExpr relative = Z.MkBVSub(i, view.Base);
        BoolExpr inside = Z.MkBVULT(relative, Z.MkZeroExt(32, view.Relative(view.Length)));
        if (view.Offset != null)
        {
            inside = Z.MkAnd(Z.MkBVUGE(relative, Z.MkZeroExt(32, view.Offset)), inside);
        }
        if (enabled != null)
        {
            inside = Z.MkAnd(enabled, inside);
        }

        Expr value = Z.MkITE(inside, Z.MkSelect(replacement, i), Z.MkSelect(state.Memory[view.Element], i));
        state.Memory[view.Element] = Z.MkLambda([i], value);
    }

    private BoolExpr AllEqual(State state, BufferView region, BitVecExpr value)
    {
        // Every slice lies within its original allocation. Count positions
        // from that base, so growing a suffix at its lower end preserves
        // the index of every previously established element.
        BufferView storage = region with { Offset = null, Length = region.Relative(region.Length) };
        BoolExpr uniform = EveryIndex(region.Offset ?? Z.MkBV(0, 32), storage.Length,
            i => Z.MkEq(Read(state, storage, i), value));
        _prover.TrackPredicate(uniform, state, [storage]);
        return uniform;
    }

    private BoolExpr EveryIndex(BitVecExpr start, BitVecExpr end, Func<BitVecExpr, BoolExpr> predicate)
    {
        BitVecExpr index = Z.MkBVConst(FreshName("index"), 32);
        BoolExpr range = Z.MkAnd(Z.MkBVSGE(index, start), _prover.BeforeEnd(index, end));
        // First abstract a fresh constant so a nested predicate cannot
        // capture the outer index. The body now uses de Bruijn indices.
        // Give the bound variable a stable display name so identical
        // predicates from source, CIL and native code share a term on replay.
        Quantifier bound = Z.MkForall([index], Z.MkImplies(range, predicate(index)));
        return Z.MkForall([index.Sort], [Z.MkSymbol("proof.range")], bound.Body);
    }
}
