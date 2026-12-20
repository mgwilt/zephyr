using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // A bulk operation introduces a counted cycle with no corresponding
    // source or CIL loop. Accept only a straight-line scalar body with
    // one conditional back edge and no jumps into its interior.
    private bool _hasBulkWrite;
    private bool HasBulkLoop => _hasBulkWrite || _hasSpanComparison || _hasSpanSearch;
    private readonly Dictionary<int, int> _bulkLoops = [];

    private const int NoWrite = -1;
    private const int NotScalar = -2;

    private static ulong Slot(int index) => 1UL << index;

    private BitVecExpr SearchPosition(Machine machine, BitVecExpr value, BitVecExpr right, uint constant) =>
        _hasSpanSearch && machine.Transfers == null && value.SortSize == 32 &&
        right.Simplify() is BitVecNum number && number.UInt64 == constant
            ? _prover.RecoverPosition(value, _method.Location) : value;

    // Register allocation may put the countdown in any volatile register
    // or red-zone slot. Look for the only updated value that is read before
    // its first definition. The symbolic step checks the proposed recurrence.
    private (int Counter, ulong Writes) BulkRegisters(ReadOnlySpan<NativeControl> body, int capacity)
    {
        ulong inputs = 0;
        ulong writes = 0;
        foreach (NativeControl operation in body)
        {
            (inputs, writes) = RegisterAnalysis.Observe(inputs, writes, operation.Inputs, operation.WrittenSlot);
        }

        ulong carried = inputs & writes;
        if (!BitOperations.IsPow2(carried) || (writes >> capacity) != 0)
        {
            throw NativeFailure("A bulk loop needs valid register writes and one loop-carried counter.");
        }

        return (BitOperations.TrailingZeroCount(carried), writes);
    }

    private sealed record ElementTransfer(BufferView View, BitVecExpr Offset, bool Store, BitVecExpr Value);

    private bool IsBulkLoop(NativeControl[] code, int start, int branch, List<(int Pc, int Target)> edges)
    {
        if (!HasBulkLoop || code[branch].Condition == null ||
            edges.Any(e => e.Target > start && e.Target <= branch))
        {
            return false;
        }

        for (int pc = start; pc < branch; pc++)
        {
            if (code[pc].WrittenSlot == NotScalar)
            {
                return false;
            }
        }

        return true;
    }

    // At the head of a nonempty transfer, 1 <= remaining <= count. The
    // loop may depend only on preserved values and this counter. Give
    // every clobbered slot, all high bits of the counter and the memory
    // read by this iteration arbitrary values. No flags carry into the cut.
    private void CheckBulkLoop(Machine machine, NativeControl[] code, int branch,
        Action<Machine, int> execute, Func<Machine, int, BoolExpr> test)
    {
        if (machine.VectorAccesses != null || machine.Search != null || machine.Reduced != null ||
            _nativeBuffers.Count == 0 && !_hasSpanComparison && !_hasSpanSearch)
        {
            throw NativeFailure("A bulk loop needs scalar registers and span storage.");
        }

        (int cursor, ulong writes) = BulkRegisters(code.AsSpan(machine.Pc, branch - machine.Pc), machine.Registers.Length);
        BitVecExpr zero = Z.MkBV(0, 32);
        BitVecExpr one = Z.MkBV(1, 32);
        // Keep the decoded operations intact in evidence. Simplifying a
        // subtraction can turn it into a multiplication by all-one bits.
        BitVecExpr count = Z.MkExtract(31, 0, machine.Registers[cursor]);
        BitVecExpr remaining = Z.MkBVConst(FreshName("bulk.remaining"), 32);
        Prove(machine.State, Z.MkBVSGT(count, zero), "the iteration count is positive");
        State iteration = machine.State.Fork(Z.MkAnd(Z.MkBVUGT(remaining, zero), Z.MkBVULE(remaining, count)));
        var step = new Machine(iteration, [.. machine.Registers]) { Transfers = [] };
        // A pair of table slices can compare without accessing caller memory.
        Word element = _nativeBuffers.Count == 0 ? Word.Int32 : _nativeBuffers.Values.First().View.Element;
        ArrayExpr original = _nativeBuffers.Count == 0 ? FreshMemory(element) : machine.State.Memory[element];
        ArrayExpr arbitrary = FreshMemory(element);
        step.State.Memory[element] = arbitrary;
        var unknown = new List<Expr> { arbitrary };
        var initial = new List<Expr> { original };
        for (int slot = 0; slot < step.Registers.Length; slot++)
        {
            if (slot != cursor && (writes & Slot(slot)) != 0)
            {
                BitVecExpr fresh = Z.MkBVConst(FreshName("bulk.scratch"), 64);
                step.Registers[slot] = fresh;
                unknown.Add(fresh);
                initial.Add(machine.Registers[slot]);
            }
        }

        BitVecExpr high = Z.MkBVConst(FreshName("bulk.high"), 32);
        step.Registers[cursor] = Z.MkConcat(high, remaining);
        unknown.Add(high);
        initial.Add(Z.MkExtract(63, 32, machine.Registers[cursor]));

        for (int pc = machine.Pc; pc < branch; pc++)
        {
            step.Pc = pc + 1;
            execute(step, pc);
        }

        // Validate the register classification too. An unchanged register
        // must be preserved for all scratch values and arbitrary memory.
        for (int slot = 0; slot < step.Registers.Length; slot++)
        {
            if ((writes & Slot(slot)) == 0 && !step.Registers[slot].Equals(machine.Registers[slot]))
            {
                throw NativeFailure("A bulk operation changed an unaccounted register.");
            }
        }

        BitVecExpr next = Z.MkBVSub(remaining, one);
        BoolExpr again = test(step, code[branch].Condition!.Value);
        bool search = _hasSpanSearch && step.Transfers is [] or [{ Store: false }];
        bool comparison = !search && _hasSpanComparison &&
            step.Transfers is [] or [{ Store: false }] or [{ Store: false }, { Store: false }];
        if (!comparison && !search && step.Transfers is not ([{ Store: true }] or [{ Store: false }, { Store: true }]))
        {
            throw NativeFailure("Expected a transfer or a read-only span comparison.");
        }

        // Infer offsets and direction from decoded accesses. These are
        // only candidates. Substitute entry values to remove all fresh
        // step symbols and prove the result for an arbitrary iteration.
        bool descending = comparison || step.Transfers.Count == 0;
        if (!descending)
        {
            BitVecExpr offset = step.Transfers[^1].Offset;
            BitVecExpr atZero = (BitVecExpr)offset.Substitute(remaining, zero);
            // Compare values at adjacent positions to avoid relying on
            // the simplifier's ordering of symbolic additions. CheckView
            // proves the inferred direction for every remaining count.
            descending = Z.MkEq(Z.MkBVAdd(atZero, one), offset.Substitute(remaining, one)).Simplify().IsTrue;
        }

        BitVecExpr index = descending ? next : Z.MkBVSub(count, remaining);
        Prove(step.State, Z.MkBVULT(index, count), "the current element is inside the span operation");
        unknown.Add(remaining);
        initial.Add(descending ? one : count);
        Expr[] variables = [.. unknown];
        Expr[] values = [.. initial];
        BitVecExpr updated = Z.MkExtract(31, 0, step.Registers[cursor]);
        if (search)
        {
            CheckScalarSearch();
            return;
        }

        if (comparison)
        {
            CheckComparison();
            return;
        }

        Prove(step.State, Z.MkAnd(Z.MkEq(updated, next), Z.MkEq(again, Z.MkBVUGT(remaining, one))),
            "the counter decreases by one and exits exactly at zero");
        ElementTransfer store = step.Transfers[^1];
        BufferView destination = CheckView(store);
        RequireWritable(machine.State, destination, _method.Location);
        ArrayExpr replacement;
        if (step.Transfers.Count == 1)
        {
            // A store without a load can fill every cell with one value,
            // or select a packed constant using the iteration index. Infer
            // the value as a function of the counter and entry state only.
            // Prove independence from arbitrary memory and clobbered slots.
            BitVecExpr value = (BitVecExpr)store.Value.Substitute(variables[..^1], values[..^1]);
            if (value.Equals(Candidate(store.Value)))
            {
                Prove(step.State, Z.MkEq(store.Value, value), "the fill value is invariant");
                replacement = Z.MkConstArray(Z.MkBitVecSort(64), value);
            }
            else
            {
                BitVecExpr address = Z.MkBVConst(FreshName("bulk.cell"), 64);
                BitVecExpr position = Z.MkExtract(31, 0, Z.MkBVSub(address, destination.Address));
                BitVecExpr cell = TransferValue(count, position, i => (BitVecExpr)value.Substitute(remaining,
                    descending ? Z.MkBVAdd(i, one) : Z.MkBVSub(count, i)));
                replacement = Z.MkLambda([address], cell);
                // Check the normalized candidate against the actual store
                // for every iteration, with arbitrary scratch registers.
                BitVecExpr current = Z.MkBVAdd(destination.Address, Z.MkZeroExt(32, index));
                Prove(step.State, Z.MkEq(store.Value, cell.Substitute(address, current)),
                    "each stored value depends only on its position and the entry state");
            }
        }
        else
        {
            ElementTransfer load = step.Transfers[0];
            BufferView source = CheckView(load);
            Prove(step.State, Z.MkEq(store.Value, load.Value), "each store preserves all bits of the preceding load");

            // Nonwrapping, equally scaled intervals. In ascending order
            // the destination starts at or before the source. Every prior
            // write is therefore strictly below the current read. Descending
            // order gives the symmetric fact, including for identical views.
            BoolExpr safe = descending ? Z.MkBVUGE(destination.Address, source.Address)
                : Z.MkBVULE(destination.Address, source.Address);
            Prove(machine.State, safe, "the traversal direction preserves all unread source elements");
            // dst + previous == src + index iff src - dst == previous - index.
            // Keep both differences at address width. This cancels any
            // common base without reasoning about carries through two sums.
            BitVecExpr previous = Z.MkBVConst(FreshName("bulk.previous"), 32);
            BoolExpr precedes = descending ? Z.MkBVUGT(previous, index) : Z.MkBVULT(previous, index);
            BitVecExpr distance = Z.MkBVSub(source.Address, destination.Address);
            BitVecExpr difference = Z.MkBVSub(Z.MkZeroExt(32, previous), Z.MkZeroExt(32, index));
            Prove(step.State, Z.MkImplies(Z.MkAnd(precedes, Z.MkBVULT(previous, count)),
                Z.MkNot(Z.MkEq(distance, difference))), "no earlier store aliases the current load", preferLinear: true);
            BitVecExpr address = Z.MkBVConst(FreshName("bulk.cell"), 64);
            BitVecExpr relative = Z.MkBVSub(address, destination.Address);
            replacement = Z.MkLambda([address], Z.MkSelect(original, Z.MkBVAdd(source.Address, relative)));
        }

        // Each index in [0, count) is visited once. Preserve all other
        // memory. The ordinary source correspondence check still compares
        // the entire resulting store and the observable return value.
        ReplaceRegion(machine.State, destination, replacement);
        ExitLoop();

        // A read-only search can terminate early at any position. Infer
        // both its stopping condition and the value left in the counter
        // from the decoded instructions. A comparison with a literal can
        // also have this shape, with a fixed negative exit value.
        void CheckScalarSearch()
        {
            if (step.Transfers is [var load])
            {
                CheckView(load);
            }

            BitVecExpr candidate = (BitVecExpr)updated.Substitute(variables[1..^1], values[1..^1]);
            // An index search encodes the remaining count by negating
            // it. A literal comparison can instead leave a fixed -1.
            // Accept the more general negative exit when both shapes
            // can occur and retain its exact value in that case.
            BoolExpr stopped = _hasSpanComparison ? Z.MkBVSLT(updated, zero) : Z.MkEq(updated, Z.MkBVNeg(remaining));
            Prove(step.State, Z.MkAnd(Z.MkEq(updated, candidate),
                Z.MkOr(Z.MkEq(updated, next), stopped),
                Z.MkEq(again, Z.MkBVSGT(updated, zero))),
                "the search stops with a negative value or advances exactly one position");

            // There are no writes. The entry memory is still current.
            BitVecExpr transition = (BitVecExpr)candidate.Substitute(arbitrary, original);
            BitVecExpr Remaining(BitVecExpr i) => descending ? Z.MkBVAdd(i, one) : Z.MkBVSub(count, i);
            BitVecExpr At(BitVecExpr i) => (BitVecExpr)transition.Substitute(remaining, Remaining(i));
            BitVecExpr found = _prover.Find(machine.State, count, descending, i => Z.MkBVSLT(At(i), zero), _method.Location);
            BitVecExpr value = _hasSpanComparison ? At(found) : Z.MkBVNeg(Remaining(found));
            BitVecExpr exit = (BitVecExpr)Z.MkITE(Z.MkBVSLT(found, zero), zero, value);
            ExitLoop();
            machine.Registers[cursor] = Z.MkConcat(Z.MkExtract(63, 32, machine.Registers[cursor]), exit);
        }

        // A comparison has no writes. Each step must either decrement
        // the positive counter on a match or leave -1 on a mismatch. Thus
        // the only exit with zero has matched every position in the range.
        void CheckComparison()
        {
            BitVecExpr mismatch = Z.MkBV(uint.MaxValue, 32);
            BoolExpr match;
            BoolExpr complete;
            if (step.Transfers is [var left, var right])
            {
                BufferView first = CheckView(left);
                BufferView second = CheckView(right);
                match = Z.MkEq(left.Value, right.Value);
                complete = EveryIndex(zero, count, i =>
                    Z.MkEq(Read(machine.State, first, i), Read(machine.State, second, i)));
                _prover.TrackPredicate(complete, machine.State, [first, second]);
            }
            else
            {
                // One or both operands come from packed immediates. Infer
                // the test from the actual step, retaining the counter and
                // arbitrary memory but eliminating all scratch variables.
                // The recurrence below must hold for *any* scratch values.
                if (step.Transfers is [var load])
                {
                    CheckView(load);
                }

                match = (BoolExpr)Z.MkEq(updated, next).Substitute(variables[1..^1], values[1..^1]);
                complete = EveryIndex(zero, count, i => (BoolExpr)match.Substitute(
                    [arbitrary, remaining], [original, Z.MkBVAdd(i, one)]));
            }

            Prove(step.State, Z.MkAnd(Z.MkEq(updated, Z.MkITE(match, next, mismatch)),
                Z.MkEq(again, Z.MkAnd(match, Z.MkBVUGT(remaining, one)))),
                "the comparison continues exactly on a match with more elements");
            ExitLoop();
            machine.Registers[cursor] = Z.MkConcat(Z.MkExtract(63, 32, machine.Registers[cursor]),
                (BitVecExpr)Z.MkITE(complete, zero, mismatch));
        }

        void ExitLoop()
        {
            for (int slot = 0; slot < machine.Registers.Length; slot++)
            {
                if ((writes & Slot(slot)) != 0)
                {
                    machine.Registers[slot] = Z.MkBVConst(FreshName("bulk.exit"), 64);
                }
            }

            machine.Comparison = null;
            machine.HasScalarAccess = true;
            machine.Pc = branch + 1;
        }

        BufferView CheckView(ElementTransfer transfer)
        {
            // Given index < count and count <= length - start with start
            // in bounds, the sum start + index cannot wrap or reach length.
            // The decoded address must use that exact element offset.
            BitVecExpr start = Candidate(transfer.Offset);
            BitVecExpr length = transfer.View.Length;
            BoolExpr fits = Z.MkAnd(Z.MkBVULE(start, length), Z.MkBVULE(count, Z.MkBVSub(length, start)),
                Z.MkBVULE(Z.MkBVAdd(start, count), length));
            Prove(machine.State, fits, "the entire transfer fits its backing span");
            // Keep the proved end bound available to later reads and
            // postconditions, including the suffix of a successful TryCopyTo.
            Assume(machine.State, fits);
            Prove(step.State, Z.MkEq(transfer.Offset, Z.MkBVAdd(start, index)),
                "each access visits the corresponding element exactly once");
            return transfer.View with { Offset = start.Simplify().Equals(zero) ? null : start, Length = count };
        }

        BitVecExpr Candidate(BitVecExpr expression) =>
            (BitVecExpr)expression.Substitute(variables, values);

        void Prove(State state, BoolExpr condition, string claim, bool preferLinear = false) =>
            _prover.Prove(state, condition, "ZPH5002",
                $"Cannot establish that {claim} in the {_prover.Layer} bulk loop at byte offset {code[branch].Offset}.",
                _method.Location, "Do not use this object. Check the decoded bounds, step and memory accesses.",
                preferLinear: preferLinear);
    }
}
