using System.Collections.Generic;
using System.Linq;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // Identify every native cycle from decoded control flow. The physical
    // registers are compared at each segment boundary regardless of whether
    // the compiler predicted a local would be live there.
    private Dictionary<int, LoopMapping[]> MatchNativeLoops(NativeControl[] code)
    {
        var edges = new List<(int Pc, int Target)>();
        for (int pc = 0; pc < code.Length; pc++)
        {
            if (code[pc].Target is { } target)
            {
                edges.Add((pc, target));
            }
        }

        SourceLoop[][] groups = SourceGuards();
        _bulkLoops.Clear();
        var backwards = new List<(int Pc, int Target)>();
        foreach (var edge in edges)
        {
            if (edge.Target >= edge.Pc)
            {
                continue;
            }

            if (IsBulkLoop(code, edge.Target, edge.Pc, edges))
            {
                _bulkLoops.Add(edge.Target, edge.Pc);
            }
            else
            {
                backwards.Add(edge);
            }
        }

        if (backwards.Count != groups.Length)
        {
            throw NativeFailure("Expected one native backward branch per source loop.");
        }

        var regions = new List<LoopRegion>(backwards.Count);
        foreach (var back in backwards)
        {
            if (back.Target == 0 ||
                code[back.Target - 1] is not ({ Returns: true } or { Condition: null, Target: not null }))
            {
                throw NativeFailure("A native loop body has a fallthrough entry.");
            }

            int[] entries = edges.Where(e => e.Pc < back.Target && e.Target >= back.Target && e.Target <= back.Pc)
                .Select(e => e.Target).Distinct().ToArray();
            if (entries is not [int guard] || guard <= back.Target ||
                edges.Any(edge => edge.Pc < guard && edge.Target > guard && edge.Target <= back.Pc))
            {
                throw NativeFailure("A native branch can bypass a loop condition.");
            }

            regions.Add(new LoopRegion(back.Target, guard, back.Pc));
        }

        if (!StructuredRegions(regions))
        {
            throw NativeFailure("Expected separate or properly nested native loop bodies.");
        }

        var result = new Dictionary<int, LoopMapping[]>();
        for (int i = 0; i < regions.Count; i++)
        {
            int guard = regions[i].Guard;
            result.Add(guard, groups[i].Select(source => new LoopMapping(source, guard,
                source.NativeSlots ?? DeclaredLocals(source).Where(l => l.Type is { IsScalar: true }).ToArray())).ToArray());
        }

        return result;
    }

    private void MatchNativeState(Machine machine, LoopMapping[] choices, NativeLayout layout, int offset)
    {
        if ((machine.Search != null || machine.Reduced != null || machine.VectorAccesses != null) &&
            choices.Any(loop => loop.Source.Head.Allocations.Any(view => view.StackSlot != null && view.LiteralBase == null)))
        {
            throw NativeFailure("A vector loop cannot carry mutable stack storage.");
        }

        if (machine.Search != null)
        {
            MatchSkippedBytes(machine, choices, layout, offset);
            return;
        }

        if (machine.Reduced != null)
        {
            MatchReduction(machine, choices, layout, offset);
            return;
        }

        if (machine.VectorAccesses != null)
        {
            MatchVectorBlock(machine, choices, layout, offset);
            return;
        }

        // A unique source transition lets us prove each live field
        // separately. With alternatives, the same path must witness every
        // field, register and caller write in one joint disjunction.
        var fields = new List<BoolExpr>();
        BoolExpr Corresponds(LoopMapping loop, State source, bool single)
        {
            var conditions = new List<BoolExpr> { source.Path, SameMemory(machine.State, source) };
            List<BitVecExpr?> values = NativeValues(source, loop.Locals);
            for (int i = 0; i < values.Count; i++)
            {
                if (values[i] is { } value)
                {
                    conditions.Add(Z.MkEq(value, _numbers.Resize(machine.Registers[layout.LiveSlots[i]], false, value.SortSize)));
                }
            }

            foreach ((int slot, uint shift, BitVecExpr bits, BoolExpr live) in NativeBufferCells(source, layout, values.Count))
            {
                BitVecExpr actual = Z.MkExtract(shift + bits.SortSize - 1, shift, machine.Registers[slot]);
                (single ? fields : conditions).Add(Z.MkImplies(live, Z.MkEq(actual, bits)));
            }

            return Z.MkAnd(conditions.ToArray());
        }

        BoolExpr match = MatchTransition(machine.State, choices, Corresponds, out string phase);
        _prover.Prove(machine.State, match, "ZPH5002",
            $"{_prover.Layer} registers or memory can differ from the source {phase} at byte offset {offset}.", choices[0].Source.Location,
            "Do not use this object. Check the loop branch and live register values.");
        _prover.ClearMemoryComparisons();
        for (int i = 0; i < fields.Count; i++)
        {
            _prover.Prove(machine.State, fields[i], "ZPH5002",
                $"{_prover.Layer} local element {i} can differ from the source {phase} at byte offset {offset}.",
                choices[0].Source.Location, "Check the local buffer index and the other fields of its packed word.");
        }
    }
}
