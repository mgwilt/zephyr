using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

/// <summary>The width and interpretation of a C# integral value. Promotions come from Roslyn.</summary>
internal readonly record struct Word(uint Width, bool Signed)
{
    public static Word Int32 => new(32, true);
    public static Word UInt32 => new(32, false);
    public static Word UInt64 => new(64, false);

    public static Word? From(ITypeSymbol? type)
    {
        if (type is INamedTypeSymbol { EnumUnderlyingType: { } underlying })
        {
            type = underlying;
        }

        return type?.SpecialType switch
        {
            SpecialType.System_SByte => new Word(8, true),
            SpecialType.System_Byte => new Word(8, false),
            SpecialType.System_Int16 => new Word(16, true),
            SpecialType.System_UInt16 or SpecialType.System_Char => new Word(16, false),
            SpecialType.System_Int32 => Int32,
            SpecialType.System_UInt32 => UInt32,
            SpecialType.System_Int64 => new Word(64, true),
            SpecialType.System_UInt64 => UInt64,
            _ => null
        };
    }
}

/// <summary>
/// An interval in a flat, element-addressed memory shared by every view of the same
/// element type. A snapshot fixes the memory at an earlier program point.
/// </summary>
internal sealed record BufferView(
    Word Element,
    BitVecExpr Base,
    BitVecExpr Length,
    BoolExpr Present,
    bool IsArray,
    ArrayExpr? Snapshot = null,
    BitVecExpr? EmptyIdentity = null,
    BitVecExpr? Offset = null,
    int? StackSlot = null,
    ILocalSymbol? Borrower = null,
    BitVecExpr? LiteralBase = null,
    int? LiteralCount = null)
{
    public BitVecExpr Address => Offset == null ? Base : Base.Context.MkBVAdd(Base, Base.Context.MkZeroExt(32, Offset));

    // Every slice is proved to fit its parent. Composing offsets before widening
    // is exact because the original extent is at most Int32.MaxValue elements.
    public BitVecExpr Relative(BitVecExpr index) => Offset == null ? index : Base.Context.MkBVAdd(Offset, index);
}

// Tuples have value semantics. Forks, copies and deconstruction share the
// elements until a field write replaces the complete immutable value.
internal sealed record TupleValue(ImmutableArray<Value> Items, INamedTypeSymbol? Type = null);

// The distance and orientation keep ^0 distinct from 0, even when
// both resolve to the same offset. A range has a second endpoint.
internal sealed record SliceIndex(BitVecExpr Distance, BoolExpr FromEnd);
internal sealed record SliceBounds(SliceIndex Start, SliceIndex? End = null);

internal readonly record struct Value(Expr? Scalar = null, Word? Type = null, BufferView? Buffer = null,
    BitVecExpr? Exact = null, TupleValue? Tuple = null, SliceBounds? Bounds = null)
{
    public BitVecExpr Bits => (BitVecExpr)Scalar!;
    public BoolExpr Condition => (BoolExpr)Scalar!;
    public Word Word => Type!.Value;
    public bool IsNull => Scalar is null && Buffer is null && Tuple is null && Bounds is null;
    public static Value Boolean(BoolExpr expression) => new(expression);
    public static Value Number(BitVecExpr expression, Word type) => new(expression, type);
    public static Value View(BufferView buffer) => new(Buffer: buffer);
    public Value WithNames(ITypeSymbol type) => Tuple != null && type is INamedTypeSymbol tuple && ProductShape.IsProduct(type)
        ? new Value(Tuple: Tuple with { Type = tuple }) : this;
}

/// <summary>The captured view and hidden counter of an indexed foreach loop.</summary>
internal sealed record Enumeration(BufferView View, ITypeSymbol Type, BitVecExpr Index, Enumeration? Enclosing);

internal sealed record Loan(ILocalSymbol Local, BufferView View, bool Writable, Location Location);

internal readonly record struct StackStore(ArrayExpr Cells, ArrayExpr Initialized);

/// <summary>A single execution path. Z3 terms are immutable and shared across forks.</summary>
internal sealed class State
{
    public Dictionary<ISymbol, Value> Bindings { get; } = new(SymbolEqualityComparer.Default);
    public Dictionary<Word, ArrayExpr> Memory { get; } = [];
    public List<BufferView> Allocations { get; } = [];
    public List<StackStore> StackBuffers { get; } = [];
    public ImmutableArray<Loan> Loans { get; set; } = [];
    public ImmutableDictionary<ISymbol, Location> Moved { get; set; } =
        ImmutableDictionary<ISymbol, Location>.Empty.WithComparers(SymbolEqualityComparer.Default);
    public Enumeration? Enumeration { get; set; }
    public int Origin { get; set; }
    public BoolExpr Path { get; set; }

    public State(BoolExpr path) => Path = path;

    private State(State state, BoolExpr path)
    {
        Path = path;
        Bindings = new(state.Bindings, SymbolEqualityComparer.Default);
        Memory = new(state.Memory);
        Allocations = new(state.Allocations);
        StackBuffers = new(state.StackBuffers);
        Loans = state.Loans;
        Moved = state.Moved;
        Enumeration = state.Enumeration;
        Origin = state.Origin;
    }

    // Stack allocations cannot alias caller storage or one another.
    // Keep the same absolute element addresses for overlap and slicing,
    // but share the cell array only with views of the same allocation.
    public ArrayExpr Storage(BufferView view) => view.Snapshot ??
        (view.StackSlot is int slot ? StackBuffers[slot].Cells : Memory[view.Element]);

    public void SetStorage(BufferView view, ArrayExpr cells)
    {
        if (view.StackSlot is int slot)
        {
            StackBuffers[slot] = StackBuffers[slot] with { Cells = cells };
        }
        else
        {
            Memory[view.Element] = cells;
        }
    }

    public State Fork(BoolExpr? condition = null) =>
        new(this, condition is null ? Path : Path.Context.MkAnd(Path, condition));
}
