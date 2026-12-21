using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // The method entry and each arbitrary source loop head start distinct
    // proof segments. A loop reached by several source paths has one head
    // per path but only one physical guard in the generated code.
    private readonly List<SourceLoop> _sourceLoops = [];
    private SourceLoop? _enclosingLoop;

    private sealed record SourceLoop(State Entry, State Head, Location Location, SourceLoop? Parent)
    {
        public List<State> Steps { get; } = [];

        // This is a proposal for native slot assignment. The independent
        // decoder must establish the correspondence on every incoming edge.
        public LoopLocal?[]? NativeSlots { get; set; }
        public LoopLocal?[]? ManagedSlots { get; set; }
    }

    private sealed record LoopMapping(SourceLoop Source, int Guard, LoopLocal?[] Locals);

    // Roslyn materializes two additional loop-carried values for an indexed
    // foreach. Both must correspond, even when the body never uses the item.
    private sealed record LoopLocal(CilType? Type, ILocalSymbol? Symbol = null, int Depth = 0)
    {
        public Value Read(State state)
        {
            if (Symbol != null)
            {
                return state.Bindings[Symbol];
            }

            Enumeration current = state.Enumeration!;
            for (int i = 0; i < Depth; i++)
            {
                current = current.Enclosing!;
            }

            return Type is { IsScalar: true } ? Value.Number(current.Index, Word.Int32) : Value.View(current.View);
        }
    }

    private SourceLoop[][] SourceGuards() => _sourceLoops.GroupBy(s => s.Location.SourceSpan.Start)
        .OrderBy(group => group.Key).Select(group => group.ToArray()).ToArray();

    private List<LoopLocal> DeclaredLocals(SourceLoop source)
    {
        var visible = _method.Model.LookupSymbols(source.Location.SourceSpan.Start)
            .OfType<ILocalSymbol>().ToHashSet(SymbolEqualityComparer.Default);
        List<LoopLocal> declared = source.Head.Bindings.Keys.OfType<ILocalSymbol>()
            .Where(local => visible.Contains(local) && !_ghosts.Contains(local))
            .OrderBy(local => local.Locations[0].SourceSpan.Start)
            .Select(local => new LoopLocal(BoundMember.LocalType(local.Type), local)).ToList();
        int depth = 0;
        for (Enumeration? current = source.Head.Enumeration; current != null; current = current.Enclosing)
        {
            declared.Add(new LoopLocal(CilImage.ParameterType(current.Type), Depth: depth));
            declared.Add(new LoopLocal(new CilType(SignatureTypeCode.Int32), Depth: depth));
            depth++;
        }

        return declared;
    }

    // Each region starts at the target of its backward branch, followed
    // by the guard, then the branch itself. Regions are either disjoint or
    // wholly inside an enclosing body. No second cycle may straddle a guard.
    private readonly record struct LoopRegion(int Start, int Guard, int End);

    private static bool StructuredRegions(List<LoopRegion> regions)
    {
        regions.Sort((left, right) => left.Start.CompareTo(right.Start));
        var enclosing = new Stack<LoopRegion>();
        foreach (LoopRegion region in regions)
        {
            while (enclosing.TryPeek(out LoopRegion previous) && previous.End < region.Start)
            {
                enclosing.Pop();
            }

            if (region.Start >= region.Guard || region.Guard > region.End ||
                enclosing.TryPeek(out LoopRegion outer) && (outer.Start == region.Start || region.End >= outer.Guard))
            {
                return false;
            }

            enclosing.Push(region);
        }

        return true;
    }

    // A path starts at method entry or an arbitrary loop head and stops at
    // the next guard. A complete outer step may resume from an inner head.
    // Only source transitions from this exact origin may cover the path.
    private BoolExpr MatchTransition(State state, LoopMapping[] choices,
        Func<LoopMapping, State, bool, BoolExpr> corresponds, out string phase)
    {
        var alternatives = new List<(LoopMapping Loop, State Source)>();
        phase = "at loop entry";
        foreach (LoopMapping choice in choices)
        {
            SourceLoop source = choice.Source;
            if (source.Entry.Origin == state.Origin)
            {
                alternatives.Add((choice, source.Entry));
            }

            foreach (State step in source.Steps)
            {
                if (step.Origin == state.Origin)
                {
                    phase = "after an iteration";
                    alternatives.Add((choice, step));
                }
            }
        }

        return alternatives.Count == 0 ? Z.MkFalse() : Z.MkOr(alternatives.Select(transition =>
            corresponds(transition.Loop, transition.Source, alternatives.Count == 1)).ToArray());
    }
}
