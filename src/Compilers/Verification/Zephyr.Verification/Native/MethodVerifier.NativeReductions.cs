using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private sealed record Reduction(BufferView View, BitVecExpr Pointer, BitVecExpr Start, byte? Marker, BitVecExpr Delta)
    {
        public int Elements => Marker.HasValue ? 64 : 16;
    }

    // Each decoder admits an indivisible group of four consecutive loads
    // and a reduction into slot 5. Neither sequence modifies condition flags.
    // Return the effective address to model the platform's scratch register.
    private BitVecExpr ExecuteReduction(Machine machine, NativeLayout layout, bool signed, byte? marker)
    {
        bool count = marker.HasValue;
        if (machine.Reduced != null || machine.Search != null || !_nativeBuffers.TryGetValue(0, out var first) ||
            first.View.Element.Width != (count ? 8 : 32) || first.View.Element.Signed != signed)
        {
            throw NativeFailure("A vector reduction must use the input element width and signedness.");
        }

        BufferView view = first.View;
        BitVecExpr pointer = machine.Registers[layout.LiveSlots[0]];
        BitVecExpr index = Z.MkExtract(31, 0, machine.Registers[layout.LiveSlots[3]]);
        if (count)
        {
            ProveMaskCount();
        }
        else if (layout == s_x64)
        {
            ProveUnpack(signed);
        }

        // Each word is widened before addition. Regrouping preserves its
        // sum modulo 2^64. At most 64 bytes contribute to a count.
        BitVecExpr sum = Z.MkBV(0, count ? 32u : 64u);
        for (uint lane = 0; lane < (count ? 64 : 16); lane++)
        {
            BitVecExpr at = Z.MkBVAdd(index, Z.MkBV(lane, 32));
            sum = Z.MkBVAdd(sum, Contribution(machine.State, view, at, marker));
        }

        machine.Registers[layout.LiveSlots[5]] = _numbers.Resize(sum, false, 64);
        machine.Reduced = new Reduction(view, pointer, index, marker, sum);
        return Z.MkBVAdd(pointer, ByteAddress(view, Z.MkZeroExt(32, index)));
    }

    // CMEQ and PCMPEQB each contribute 0xff for a match. Arm64 negates
    // the byte sum of all masks. SSE2 negates groups of four before two
    // unsigned sums of eight lanes. The lemma applies to both group sizes.
    private void ProveMaskCount()
    {
        BitVecExpr matches = Z.MkBVConst(FreshName("vector.matches"), 32);
        BitVecExpr masks = Z.MkBVMul(Z.MkExtract(7, 0, matches), Z.MkBV(255, 8));
        var state = new State(Z.MkBVULE(matches, Z.MkBV(64, 32)));
        _prover.Prove(state, Z.MkEq(matches, Z.MkZeroExt(24, Z.MkBVNeg(masks))), "ZPH5002",
            "Negating the packed match masks must recover the exact number of matches.", _method.Location);
    }

    private void ProveUnpack(bool signed)
    {
        BitVecExpr word = Z.MkBVConst(FreshName("vector.word"), 32);
        BitVecExpr mask = signed ? SignHigh(word) : Z.MkBV(0, 32);
        _prover.Prove(new State(Z.MkTrue()), Z.MkEq(Z.MkConcat(mask, word), _numbers.Resize(word, signed, 64)),
            "ZPH5002", "Unpacking must extend the input word before adding it.", _method.Location);
    }

    private BitVecExpr Contribution(State state, BufferView view, BitVecExpr index, byte? marker)
    {
        BitVecExpr element = Read(state, view, index);
        return marker.HasValue
            ? (BitVecExpr)Z.MkITE(Z.MkEq(element, Z.MkBV(marker.Value, 8)), Z.MkBV(1, 32), Z.MkBV(0, 32))
            : _numbers.Resize(element, view.Element.Signed, 64);
    }

    private void MatchReduction(Machine machine, LoopMapping[] choices, NativeLayout layout, int offset)
    {
        Reduction block = machine.Reduced!;
        if (choices is not [{ Locals: [{ Symbol: { } total }, { } cursor, ..] } loop] ||
            loop.Locals.Skip(2).Any(local => local != null) || loop.Source.Parent != null ||
            loop.Source.Head.Origin != machine.State.Origin || machine.HasScalarAccess ||
            machine.VectorAccesses != null || _method.Symbol.Parameters.Length != 1 ||
            total.Type.SpecialType != (block.Marker.HasValue ? SpecialType.System_Int32 : SpecialType.System_Int64) ||
            cursor.Symbol != null && cursor.Symbol.Type.SpecialType != SpecialType.System_Int32 ||
            cursor.Symbol == null && (loop.Source.Head.Enumeration == null || cursor.Depth != 0 || cursor.Type is not { IsScalar: true }))
        {
            throw NativeFailure("A reduction needs a single loop with a scalar accumulator and an index.");
        }

        State head = loop.Source.Head;
        BitVecExpr index = cursor.Read(head).Bits;
        BitVecExpr end = Z.MkBVAdd(Z.MkZeroExt(32, index), Z.MkBV(block.Elements, 64));
        // The full 64 bytes fit inside the span. Its valid ABI extent bounds
        // the scaled address and the last byte of the load at displacement 48.
        _prover.Prove(machine.State, Z.MkAnd(Z.MkEq(index, block.Start),
            Z.MkEq(block.Pointer, ByteAddress(block.View, block.View.Address)),
            Z.MkBVULE(end, Z.MkZeroExt(32, block.View.Length))), "ZPH5002",
            $"The reduction ending at byte offset {offset} can read outside the next {block.Elements} elements.",
            loop.Source.Location);

        Value before = head.Bindings[total];
        List<BitVecExpr?> values = NativeValues(head, loop.Locals);
        values[2] = Z.MkBVAdd(before.Bits, block.Delta);
        values[3] = Z.MkExtract(31, 0, end);
        CheckBlockRegisters(machine, loop, layout, values, [], block.Elements);

        State single = head.Fork();
        ConstrainNativeBuffers(single);
        Assume(single, Z.MkBVULT(index, block.View.Length));
        BitVecExpr item = Contribution(single, block.View, index, block.Marker);
        single.Bindings[total] = Value.Number(Z.MkBVAdd(before.Bits, item), before.Word);
        BitVecExpr next = Z.MkBVAdd(index, Z.MkBV(1, 32));
        if (cursor.Symbol != null)
        {
            single.Bindings[cursor.Symbol] = Value.Number(next, Word.Int32);
        }
        else
        {
            single.Enumeration = single.Enumeration! with { Index = next };
        }

        // The previously proved source invariant is inductive for this
        // scalar transition. It applies to each lane, including the tail
        // of a full block where fewer than 64 bytes remain.
        var step = new Machine(single, NativeRegisters(single, layout, loop.Locals));
        MatchNativeState(step, choices, layout, offset);
    }
}
