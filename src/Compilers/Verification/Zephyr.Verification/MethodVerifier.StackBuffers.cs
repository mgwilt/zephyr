using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // Roslyn represents safe stackalloc expressions as a bound OperationKind.None.
    // Only use the syntax to identify the operation. Its children include the
    // bound length and each initializer after implicit numeric conversions.
    private Value AllocateStack(IOperation operation, State state)
    {
        IOperation parent = operation;
        while (parent.Parent is IConversionOperation or IParenthesizedOperation)
        {
            parent = parent.Parent;
        }

        if (parent.Parent is not IVariableInitializerOperation || !IsSpan(operation.Type) ||
            ElementType(operation.Type) is not { } element ||
            operation.Syntax.Ancestors().Any(s => s is ForStatementSyntax or CommonForEachStatementSyntax or
                WhileStatementSyntax or DoStatementSyntax))
        {
            throw VerificationFailure.Unsupported(operation, "Declare a local stack span outside loops.");
        }

        int? count = operation.Syntax switch
        {
            StackAllocArrayCreationExpressionSyntax array => array.Initializer?.Expressions.Count,
            ImplicitStackAllocArrayCreationExpressionSyntax array => array.Initializer.Expressions.Count,
            _ => throw VerificationFailure.Unsupported(operation)
        };
        IOperation[] operands = operation.ChildOperations.ToArray();
        if (operands.Length != 1 + (count ?? 0) || Word.From(operands[0].Type) != Word.Int32)
        {
            throw VerificationFailure.Unsupported(operation, "Expected an integer stack size followed by converted elements.");
        }

        Location location = operation.Syntax.GetLocation();
        BitVecExpr length = Eval(operands[0], state).Bits;
        BufferView buffer = StackBuffer(state, element, length, location);
        if (count is { } size)
        {
            _prover.Prove(state, Z.MkEq(length, Z.MkBV(size, 32)), "ZPH2005",
                "The stack buffer size must match its initializer.", location);
            for (int i = 0; i < size; i++)
            {
                Value item = Eval(operands[i + 1], state);
                Write(state, buffer, Z.MkBV(i, 32), item, operands[i + 1].Syntax.GetLocation());
            }
        }

        return Value.View(buffer);
    }

    private BufferView StackBuffer(State state, Word element, BitVecExpr length, Location location, bool literal = false)
    {
        // The portable model uses nonnegative 32-bit byte counts. As with
        // managed arrays, sufficient physical storage is an environment assumption.
        uint limit = int.MaxValue / (element.Width / 8);
        _prover.Prove(state, Z.MkBVULE(length, Z.MkBV(limit, 32)), "ZPH2005",
            "The stack buffer length may be negative or its byte size too large.", location,
            "Bound the number of elements before allocating stack storage.");
        EnsureMemory(state, element);
        int slot = state.StackBuffers.Count;
        BitVecExpr address = Z.MkBV((3UL << 62) + ((ulong)slot << 32), 64);
        var buffer = new BufferView(element, address, length, Z.MkTrue(), false, StackSlot: slot);
        state.Allocations.Add(buffer);
        ArrayExpr cells = literal ? Z.MkConstArray(Z.MkBitVecSort(64), Z.MkBV(0, element.Width)) : InitialMemory(element);
        state.StackBuffers.Add(new(cells, Z.MkConstArray(Z.MkBitVecSort(32), Z.MkFalse())));
        return buffer;
    }

    private void MarkInitialized(State state, BufferView region)
    {
        if (region.StackSlot is not int slot)
        {
            return;
        }

        StackStore store = state.StackBuffers[slot];
        if (region.Length is BitVecNum { UInt64: 1 })
        {
            state.StackBuffers[slot] = store with
            {
                Initialized = Z.MkStore(store.Initialized, region.Offset ?? Z.MkBV(0, 32), Z.MkTrue())
            };
            return;
        }

        BitVecExpr i = Z.MkBVConst(FreshName("initialized"), 32);
        BitVecExpr offset = region.Offset == null ? i : Z.MkBVSub(i, region.Offset);
        BoolExpr written = Z.MkBVULT(offset, region.Length);
        var previous = (BoolExpr)Z.MkSelect(store.Initialized, i);
        state.StackBuffers[slot] = store with { Initialized = Z.MkLambda([i], Z.MkOr(written, previous)) };
    }

    // A borrowed slice inherits the original allocation's bitmap. Prove a
    // single read, or ask for any missing cell in a whole region passed onward.
    private void RequireInitialized(State state, BufferView region, Location location, BitVecExpr? index = null)
    {
        if (region.StackSlot is not int slot)
        {
            return;
        }

        BitVecExpr i = index ?? Z.MkBVConst(FreshName("read.index"), 32);
        var initialized = (BoolExpr)Z.MkSelect(state.StackBuffers[slot].Initialized, region.Relative(i));
        BoolExpr valid = index == null ? Z.MkImplies(Z.MkBVULT(i, region.Length), initialized) : initialized;
        _prover.Track("$index", Value.Number(i, Word.Int32));
        _prover.Track("$length", Value.Number(region.Length, Word.Int32));
        _prover.Prove(state, valid, "ZPH2015", "The stack span may expose an uninitialized element.", location,
            "Initialize this region with an initializer, Clear, Fill, a successful copy or explicit writes before reading it.");
        _prover.Untrack("$index");
        _prover.Untrack("$length");
    }
}
