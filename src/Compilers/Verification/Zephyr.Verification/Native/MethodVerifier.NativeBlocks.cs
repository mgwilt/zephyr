using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // The copy and fill instructions use one volatile vector register.
    // A store must write all 128 bits from either the preceding load or
    // the constant byte broadcast at the start of this transfer.
    private readonly record struct VectorAccess(BitVecExpr Pointer, BitVecExpr Offset);

    private void BroadcastByte(Machine machine, byte value)
    {
        if (machine.VectorAccesses != null || machine.Search != null)
        {
            throw NativeFailure("A vector fill must start with a single constant broadcast.");
        }

        machine.FillByte = value;
        machine.VectorAccesses = [];
    }

    private void RecordVectorAccess(Machine machine, bool store, BitVecExpr pointer, BitVecExpr offset)
    {
        if (machine.Search != null)
        {
            throw NativeFailure("A search cannot be interleaved with a vector transfer.");
        }

        List<VectorAccess> accesses = machine.VectorAccesses ??= [];
        bool fill = machine.FillByte.HasValue;
        if (store != (fill || accesses.Count % 2 == 1) || accesses.Count >= (fill ? 4 : 8))
        {
            throw NativeFailure("Expected up to four complete vector copies or constant stores.");
        }

        accesses.Add(new VectorAccess(pointer, offset));
    }

    // At an arbitrary head, one byte transfer and one cursor increment must
    // simulate a source step. On this machine path, all accesses must cover
    // consecutive subranges and the machine must advance exactly that far.
    // The scalar invariant is inductive. The limit and pointers stay fixed
    // and all intermediate cursors fit, so the one-byte obligation applies
    // repeatedly. Non-overlap keeps each source byte stable until its read.
    private void MatchVectorBlock(Machine machine, LoopMapping[] choices, NativeLayout layout, int offset)
    {
        List<VectorAccess> accesses = machine.VectorAccesses!;
        int stride = machine.FillByte.HasValue ? 1 : 2;
        if (choices is not [{ Locals: [{ Symbol: { Type.SpecialType: SpecialType.System_Int32 } cursor }] } loop] ||
            loop.Source.Head.Origin != machine.State.Origin || loop.Source.Parent != null ||
            _method.Symbol.Parameters.Length != 2 || !_nativeBuffers.TryGetValue(0, out var first) ||
            !_nativeBuffers.TryGetValue(stride == 1 ? 0 : 2, out var output) || !output.Writable ||
            first.View.Element.Width != 8 || machine.HasScalarAccess || accesses.Count == 0 || accesses.Count % stride != 0 ||
            stride == 1 && _method.Symbol.Parameters[1].Type.SpecialType != SpecialType.System_Int32)
        {
            throw NativeFailure("Expected a byte-copy or byte-fill loop with a single cursor.");
        }

        State head = loop.Source.Head;
        BufferView? source = stride == 2 ? first.View : null;
        BufferView destination = output.View;
        BitVecExpr limit = source?.Length ?? head.Bindings[_method.Symbol.Parameters[1]].Bits;
        BitVecExpr index = head.Bindings[cursor].Bits;
        BitVecExpr start = Z.MkZeroExt(32, index);
        int count = accesses.Count / stride * 16;
        BitVecExpr end = Z.MkBVAdd(start, Z.MkBV(count, 64));
        BoolExpr separate = source == null ? Z.MkTrue() : Disjoint(source, destination);
        _prover.Prove(machine.State, Z.MkAnd(separate,
            Z.MkBVULE(end, Z.MkZeroExt(32, limit)),
            Z.MkBVULE(end, Z.MkZeroExt(32, destination.Length))), "ZPH5002",
            $"The block ending at byte offset {offset} can overlap or leave its spans.", loop.Source.Location);

        // Check the actual decoded base and the full displacement. The
        // previous check bounds the last byte, and the ABI assumptions
        // bound both one-past-end addresses. No effective address can wrap.
        var exact = new List<BoolExpr>();
        for (int i = 0; i < accesses.Count; i++)
        {
            BitVecExpr position = Z.MkBVAdd(start, Z.MkBV(i / stride * 16, 64));
            BufferView view = source != null && i % 2 == 0 ? source : destination;
            exact.Add(Z.MkEq(accesses[i].Pointer, view.Address));
            exact.Add(Z.MkEq(accesses[i].Offset, position));
        }

        List<BitVecExpr?> values = NativeValues(head, loop.Locals);
        values[^1] = Z.MkExtract(31, 0, end);
        CheckBlockRegisters(machine, loop, layout, values, exact, count);

        // Only assume one-byte bounds here. Reusing the vector branch guard
        // for this check would omit the last fifteen positions of a block.
        State single = head.Fork();
        ConstrainNativeBuffers(single);
        Assume(single, Z.MkAnd(separate, Z.MkBVULT(index, limit), Z.MkBVULT(index, destination.Length)));
        BitVecExpr data = source == null ? Z.MkBV(machine.FillByte!.Value, 8) : Read(single, source, index);
        Write(single, destination, index, Value.Number(data, destination.Element), loop.Source.Location);
        single.Bindings[cursor] = Value.Number(Z.MkBVAdd(index, Z.MkBV(1, 32)), Word.Int32);
        var step = new Machine(single, NativeRegisters(single, layout, loop.Locals));
        MatchNativeState(step, choices, layout, offset);
    }

    private void CheckBlockRegisters(Machine machine, LoopMapping loop, NativeLayout layout,
        List<BitVecExpr?> values, List<BoolExpr> exact, int count)
    {
        for (int i = 0; i < values.Count; i++)
        {
            if (values[i] is { } value)
            {
                exact.Add(Z.MkEq(value, _numbers.Resize(machine.Registers[layout.LiveSlots[i]], false, value.SortSize)));
            }
        }

        _prover.Prove(machine.State, Z.MkAnd(exact.ToArray()), "ZPH5002",
            $"The vector transfer or cursor advance can differ from {count} consecutive source iterations.",
            loop.Source.Location);
    }
}
