using System.Collections.Generic;
using System.Linq;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // Compare all caller-observable cells, including those outside the declared
    // write set. Fresh local allocations occupy a disjoint half of the address
    // space and cannot escape. Their contents may differ between implementations.
    private BoolExpr SameMemory(State actual, State expected, bool assumePath = false)
    {
        var facts = new List<BoolExpr>();
        foreach (Word element in _entry.Memory.Keys)
        {
            BitVecExpr address;
            BufferView? region = assumePath ? _writes.FirstOrDefault(view => view.Element == element) : null;
            if (region != null)
            {
                // Split an arbitrary 64-bit offset into two independent
                // halves. The low half is already an element index for
                // induction. The high half keeps the entire address space
                // observable, including every cell outside the write set.
                BitVecExpr high = Z.MkBVConst(FreshName("memory.high"), 32);
                BitVecExpr low = Z.MkBVConst(FreshName("memory.low"), 32);
                address = Z.MkBVAdd(region.Base, Z.MkConcat(high, low));
            }
            else
            {
                address = Z.MkBVConst(FreshName("memory.address"), 64);
            }

            Expr before = Z.MkSelect(expected.Memory[element], address);
            Expr after = Z.MkSelect(actual.Memory[element], address);
            BoolExpr observable = actual.Allocations.Count == 0 && expected.Allocations.Count == 0
                ? Z.MkTrue() : Z.MkBVULT(address, Z.MkBV(1UL << 63, 64));
            // When checking a single source exit its path is already
            // asserted. A model may leave universal premises unevaluated.
            _prover.TrackMemory(assumePath ? observable : Z.MkAnd(expected.Path, observable),
                element, address, before, after, region?.Base);
            facts.Add(Z.MkImplies(observable, Z.MkEq(after, before)));
        }

        return facts.Count == 0 ? Z.MkTrue() : Z.MkAnd(facts.ToArray());
    }

    // At a loop cut, a later iteration can still observe initialized scratch
    // cells. Check their extent, initialized status and contents at an arbitrary
    // index before using the source loop head to start the next CIL iteration.
    private BoolExpr SameScratch(State actual, State expected)
    {
        if (actual.StackInitialization.Count != expected.StackInitialization.Count ||
            actual.Allocations.Count != expected.Allocations.Count)
        {
            return Z.MkFalse();
        }

        var facts = new List<BoolExpr>();
        foreach (BufferView view in expected.Allocations)
        {
            if (view.IsArray)
            {
                BufferView? array = actual.Allocations.SingleOrDefault(b => b.IsArray && b.Base.Equals(view.Base));
                if (array == null || array.Element != view.Element)
                {
                    return Z.MkFalse();
                }

                BitVecExpr cell = Z.MkBVConst(FreshName("array.index"), 32);
                facts.Add(SameView(view, array));
                facts.Add(Z.MkImplies(Z.MkBVULT(cell, view.Length),
                    Z.MkEq(Read(expected, view, cell), Read(actual, array, cell))));
                continue;
            }

            int slot = view.StackSlot!.Value;
            BufferView other = actual.Allocations.Single(b => b.StackSlot == slot);
            if (other.Element != view.Element)
            {
                return Z.MkFalse();
            }

            BitVecExpr index = Z.MkBVConst(FreshName("scratch.index"), 32);
            var initialized = (BoolExpr)Z.MkSelect(expected.StackInitialization[slot], index);
            var available = (BoolExpr)Z.MkSelect(actual.StackInitialization[slot], index);
            BoolExpr live = Z.MkAnd(Z.MkBVULT(index, view.Length), initialized);
            facts.Add(SameView(view, other));
            facts.Add(Z.MkImplies(live, Z.MkAnd(available,
                Z.MkEq(Read(expected, view, index), Read(actual, other, index)))));
        }

        return facts.Count == 0 ? Z.MkTrue() : Z.MkAnd(facts.ToArray());
    }
}
