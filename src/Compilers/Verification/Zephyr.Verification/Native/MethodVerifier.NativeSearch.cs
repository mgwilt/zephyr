using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private sealed record ByteSearch(BitVecExpr Start, BitVecExpr First, BoolExpr Any);

    private void ExecuteByteSearch(Machine machine, NativeLayout layout, int offset)
    {
        if (machine.HasScalarAccess || machine.Reduced != null || machine.VectorAccesses != null ||
            machine.Search != null || !_nativeBuffers.TryGetValue(0, out var input) ||
            input.View.Element.Width != 8 || input.View.Element.Signed ||
            _method.Symbol.Parameters is not [_, { Type.SpecialType: SpecialType.System_Byte }] ||
            _method.Symbol.ReturnType.SpecialType != SpecialType.System_Int32 ||
            machine.Loop is not { Locals: [{ Symbol: { Type.SpecialType: SpecialType.System_Int32 } cursor }] } loop ||
            _sourceLoops.Count != 1 || loop.Source.Head.Origin != machine.State.Origin)
        {
            throw NativeFailure("A block search needs a byte span, a byte delimiter and one loop index.");
        }

        State head = loop.Source.Head;
        BufferView view = input.View;
        BitVecExpr pointer = machine.Registers[layout.LiveSlots[0]];
        BitVecExpr start = Z.MkExtract(31, 0, machine.Registers[layout.LiveSlots[3]]);
        BitVecExpr marker = Z.MkExtract(7, 0, machine.Registers[layout.LiveSlots[2]]);
        BitVecExpr end = Z.MkBVAdd(Z.MkZeroExt(32, start), Z.MkBV(64, 64));
        BitVecExpr index = head.Bindings[cursor].Bits;
        BitVecExpr delimiter = head.Bindings[_method.Symbol.Parameters[1]].Bits;

        // Check the entire read even when the first byte matches.
        _prover.Prove(machine.State, Z.MkAnd(Z.MkEq(pointer, view.Address), Z.MkEq(start, index),
            Z.MkEq(marker, delimiter), Z.MkBVULE(end, Z.MkZeroExt(32, view.Length))), "ZPH5002",
            "A block search can use the wrong delimiter, cursor or span extent.", loop.Source.Location);

        // First establish the two possible source steps for an arbitrary
        // position. A nonmatch preserves memory and advances by one. A
        // match returns that position without any other observable effect.
        State single = head.Fork();
        ConstrainNativeBuffers(single);
        Assume(single, Z.MkBVULT(index, view.Length));
        BoolExpr hit = Z.MkEq(Read(single, view, index), delimiter);
        State miss = single.Fork(Z.MkNot(hit));
        miss.Bindings[cursor] = Value.Number(Z.MkBVAdd(index, Z.MkBV(1, 32)), Word.Int32);
        var step = new Machine(miss, NativeRegisters(miss, layout, loop.Locals));
        MatchNativeState(step, [loop], layout, offset);
        State found = single.Fork(hit);
        var exit = new Machine(found, NativeRegisters(found, layout, loop.Locals));
        exit.Registers[0] = Z.MkZeroExt(32, index);
        CheckNativeExit(exit, layout, offset);

        // Each mask bit i corresponds to the byte at start + i. BSF with
        // the zero replacement and RBIT followed by CLZ both choose the
        // least set bit, returning 64 if the mask is empty.
        var matches = new BoolExpr[64];
        BitVecExpr first = Z.MkBV(64, 32);
        for (int i = 63; i >= 0; i--)
        {
            BitVecExpr at = Z.MkBVAdd(start, Z.MkBV(i, 32));
            matches[i] = Z.MkEq(Read(machine.State, view, at), marker);
            first = (BitVecExpr)Z.MkITE(matches[i], Z.MkBV(i, 32), first);
        }

        if (layout == s_x64)
        {
            ProveX64Mask();
            machine.Registers[0] = Z.MkBV(64, 64);
            // Flags and both scratch registers are dead after the search.
            // Require subsequent instructions to work for arbitrary contents.
            machine.Comparison = null;
            machine.Registers[1] = Z.MkBVConst(FreshName("search.rcx"), 64);
            machine.Registers[2] = Z.MkBVConst(FreshName("search.rdx"), 64);
        }
        else
        {
            ProveArm64Mask();
            machine.Registers[6] = Z.MkBVAdd(pointer, Z.MkZeroExt(32, start));
        }

        machine.Registers[layout.LiveSlots[5]] = Z.MkZeroExt(32, first);
        machine.Search = new ByteSearch(start, first, Z.MkOr(matches));
    }

    private void MatchSkippedBytes(Machine machine, LoopMapping[] choices, NativeLayout layout, int offset)
    {
        if (machine.HasScalarAccess || choices is not [var loop] || loop != machine.Loop)
        {
            throw NativeFailure("A search can skip bytes only inside its own read-only loop.");
        }

        ByteSearch block = machine.Search!;
        _prover.Prove(machine.State, Z.MkNot(block.Any), "ZPH5002",
            "A search can skip an earlier delimiter.", loop.Source.Location);
        List<BitVecExpr?> values = NativeValues(loop.Source.Head, loop.Locals);
        values[3] = Z.MkBVAdd(block.Start, Z.MkBV(64, 32));
        CheckBlockRegisters(machine, loop, layout, values, [], 64);
    }

    private void CheckSearchExit(Machine machine, int offset)
    {
        if (machine.HasScalarAccess)
        {
            throw NativeFailure("A block search cannot mix scalar and packed accesses.");
        }

        ByteSearch block = machine.Search!;
        BitVecExpr returned = Z.MkExtract(31, 0, machine.Registers[0]);
        _prover.Prove(machine.State, Z.MkAnd(block.Any, Z.MkBVULT(block.First, Z.MkBV(64, 32)),
            Z.MkEq(returned, Z.MkBVAdd(block.Start, block.First))), "ZPH5002",
            $"The block search at byte offset {offset} can return the wrong position.", machine.Loop!.Source.Location);
    }

    private void ProveArm64Mask()
    {
        // LD4 distributes each consecutive group of four bytes to the
        // same lane of V0..V3. Prove two adjacent groups in one halfword.
        BitVecExpr bits = Z.MkBVConst(FreshName("search.flags"), 8);
        BitVecExpr Flag(uint bit) => Z.MkSignExt(7, Z.MkExtract(bit, bit, bits));
        BitVecExpr Insert(BitVecExpr a, BitVecExpr b, int shift) => Z.MkBVOR(
            Z.MkBVAND(a, Z.MkBV((1 << shift) - 1, 8)), Z.MkBVSHL(b, Z.MkBV(shift, 8)));
        BitVecExpr Nibble(uint bit) => Z.MkBVAND(Insert(Insert(Flag(bit), Flag(bit + 1), 1),
            Insert(Flag(bit + 2), Flag(bit + 3), 1), 2), Z.MkBV(15, 8));
        BitVecExpr pair = Z.MkConcat(Nibble(4), Nibble(0));
        BitVecExpr packed = Z.MkBVAdd(pair, Z.MkBVLSHR(pair, Z.MkBV(4, 16)));
        _prover.Prove(new State(Z.MkTrue()), Z.MkEq(bits, Z.MkExtract(7, 0, packed)), "ZPH5002",
            "Narrowing the comparison masks must keep each byte in order.", _method.Location);
    }

    private void ProveX64Mask()
    {
        // Each PMOVMSKB places the first byte's sign bit in bit zero.
        // Check the 32-bit shifts and the final 64-bit concatenation.
        BitVecExpr bits = Z.MkBVConst(FreshName("search.flags"), 64);
        BitVecExpr Mask(uint bit) => Z.MkZeroExt(16, Z.MkExtract(bit + 15, bit, bits));
        BitVecExpr Pair(uint bit) => Z.MkZeroExt(32,
            Z.MkBVOR(Mask(bit), Z.MkBVSHL(Mask(bit + 16), Z.MkBV(16, 32))));
        BitVecExpr packed = Z.MkBVOR(Pair(0), Z.MkBVSHL(Pair(32), Z.MkBV(32, 64)));
        _prover.Prove(new State(Z.MkTrue()), Z.MkEq(bits, packed), "ZPH5002",
            "The register shifts must preserve the order of all 64 mask bits.", _method.Location);
    }
}
