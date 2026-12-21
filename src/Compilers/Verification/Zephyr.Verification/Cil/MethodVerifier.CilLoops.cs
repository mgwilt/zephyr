using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // A guard can correspond to several source paths. Retain the union of
    // the mapped CIL locals. Native register liveness also keeps any actual
    // read of an unmapped temporary. Its initial value remains arbitrary.
    private readonly Dictionary<int, ImmutableArray<int>> _observedLocals = [];
    internal IReadOnlyDictionary<int, ImmutableArray<int>> ObservedLocals => _observedLocals;
    private bool _eliminatedLoops;

    // Recognize structured compiler loops with a unique entry and one
    // backward branch each. Removing the guards must break every cycle.
    private Dictionary<int, LoopMapping[]> MatchCilLoops(CilBody body, Dictionary<int, CilInstruction> instructions, HashSet<int> descriptors)
    {
        if (_sourceLoops.Count == 0)
        {
            // Decode has already checked that this graph is acyclic.
            return [];
        }

        // A total source routine may be replaced by straight-line code
        // or a framework intrinsic. There is no candidate loop head to
        // relate to the source. Check all possible exits instead.
        _eliminatedLoops = _method.Total && _sourceReturns.Count != 0 && CilInstruction.GetAcyclicOrder(instructions) != null;
        if (_eliminatedLoops)
        {
            return [];
        }

        SourceLoop[][] groups = SourceGuards();
        CilInstruction[] backwards = instructions.Values.Where(i => i.Targets?.Any(t => t < i.Next) == true)
            .OrderBy(i => i.Offset).ToArray();
        if (backwards.Length != groups.Length)
        {
            throw CilImage.Unsupported(_method, "Expected one backward branch per source loop.");
        }

        var regions = new List<LoopRegion>(backwards.Length);
        foreach (CilInstruction back in backwards)
        {
            if (back.Targets is not [int start])
            {
                throw CilImage.Unsupported(_method, "A loop needs a single backward target.");
            }

            int guard = CilInstruction.FindGuard(instructions.Values, start, back.Offset, _method);
            CheckCilLoopShape(instructions, start, guard, back.Offset);
            regions.Add(new LoopRegion(start, guard, back.Offset));
        }

        if (!StructuredRegions(regions))
        {
            throw CilImage.Unsupported(_method, "Expected separate or properly nested loop bodies.");
        }

        var result = new Dictionary<int, LoopMapping[]>();
        var namedSlots = new Dictionary<ILocalSymbol, int>(SymbolEqualityComparer.Default);
        for (int i = 0; i < regions.Count; i++)
        {
            LoopRegion region = regions[i];
            HashSet<int> live = LiveLocals(instructions, region.Guard);
            LoopMapping[] mappings = groups[i].Select(source =>
                MapLoopLocals(source, body, instructions, region, descriptors, live, namedSlots)).ToArray();
            result.Add(region.Guard, mappings);
            _observedLocals[region.Guard] = [.. Enumerable.Range(0, body.Locals.Length)
                .Where(slot => mappings.Any(mapping => mapping.Locals[slot] != null))];
        }

        return result;
    }

    // Roslyn can place a temporary declared after a loop before the
    // cursor in the local signature. Prefer slots that can be read on
    // some path from the guard before the next assignment. An address
    // load counts as a read. This is only a proposal. Every incoming edge
    // must establish the correspondence, even for a conditional store.
    private HashSet<int> LiveLocals(Dictionary<int, CilInstruction> instructions, int guard)
    {
        var live = new HashSet<int>();
        var visited = new HashSet<int>();
        var pending = new Stack<int>();
        foreach (int slot in instructions.Values.Select(ReadSlot).Where(i => i >= 0).Distinct())
        {
            visited.Clear();
            pending.Clear();
            pending.Push(guard);
            while (pending.TryPop(out int offset))
            {
                _cancellation.ThrowIfCancellationRequested();
                if (!visited.Add(offset) || !instructions.TryGetValue(offset, out CilInstruction instruction))
                {
                    continue;
                }

                if (instruction.LocalSlot == slot)
                {
                    if (ReadSlot(instruction) == slot)
                    {
                        live.Add(slot);
                        break;
                    }

                    // A store kills the incoming value on this path.
                    continue;
                }

                if (instruction.Fallthrough >= 0)
                {
                    pending.Push(instruction.Fallthrough);
                }

                foreach (int target in instruction.Targets ?? [])
                {
                    pending.Push(target);
                }
            }
        }

        return live;
    }

    private static int ReadSlot(CilInstruction instruction) =>
        instruction.Code is >= ILOpCode.Stloc_0 and <= ILOpCode.Stloc_3 or ILOpCode.Stloc or ILOpCode.Stloc_s
            ? -1 : instruction.LocalSlot;

    private void CheckCilLoopShape(Dictionary<int, CilInstruction> instructions, int start, int guard, int end)
    {
        foreach (CilInstruction instruction in instructions.Values)
        {
            if (instruction.Code == ILOpCode.Localloc && instruction.Offset >= start && instruction.Offset <= end)
            {
                throw CilImage.Unsupported(_method, "Allocate stack storage before entering the loop.");
            }

            foreach (int target in instruction.Targets ?? [])
            {
                if (instruction.Offset < guard && target > guard && target <= end)
                {
                    throw CilImage.Unsupported(_method, "A branch bypasses the loop condition.");
                }
            }
        }
    }

    // Declaration order only proposes a correspondence. The guard can reuse
    // a hidden index from an earlier foreach even when the collection lives
    // in a later slot. Match the guard's hidden reads before named locals.
    private LoopMapping MapLoopLocals(SourceLoop source, CilBody body,
        Dictionary<int, CilInstruction> instructions, LoopRegion region, HashSet<int> descriptors,
        HashSet<int> live, Dictionary<ILocalSymbol, int> namedSlots)
    {
        var (_, guard, end) = region;
        List<LoopLocal> declared = DeclaredLocals(source);
        var locals = new LoopLocal?[body.Locals.Length];
        // Retain the enclosing loop's proposed mapping, including captures
        // hidden by a nested foreach. Its counter must survive the inner step.
        if (source.Parent is { ManagedSlots: { } inherited } parent)
        {
            int depth = ReferenceEquals(parent.Head.Enumeration, source.Head.Enumeration) ? 0 : 1;
            for (int i = 0; i < inherited.Length; i++)
            {
                if (inherited[i] is not { } previous)
                {
                    continue;
                }

                LoopLocal candidate = previous.Symbol == null ? previous with { Depth = previous.Depth + depth } : previous;
                if (declared.Remove(candidate))
                {
                    locals[i] = candidate;
                }
            }
        }

        int[] guardReads = instructions.Values.Where(i => i.Offset >= guard && i.Offset <= end)
            .OrderBy(i => i.Offset).Select(ReadSlot).Where(i => i >= 0).Distinct().ToArray();
        foreach (LoopLocal local in declared.OrderBy(l => l.Symbol != null))
        {
            IEnumerable<int> candidates = Enumerable.Range(0, locals.Length)
                .OrderByDescending(live.Contains);
            if (local.Symbol == null)
            {
                candidates = guardReads.Concat(candidates);
            }
            else if (namedSlots.TryGetValue(local.Symbol, out int previous))
            {
                // A cursor from an earlier loop can still be in scope but
                // no longer read. Keep its proposed slot ahead of a later
                // loop's live counter. Each edge still proves the mapping.
                candidates = candidates.Prepend(previous);
            }

            int slot = candidates.FirstOrDefault(i => i < locals.Length && locals[i] == null &&
                local.Type == body.Locals[i], -1);
            if (slot < 0)
            {
                // Release builds can coalesce the named span and the hidden
                // foreach capture into one descriptor. Only share an existing
                // mapping when their bound views are identical at every cut.
                if (local.Symbol != null && local.Type is { IsSpan: true } &&
                    locals.Any(other => other != null && other.Type == local.Type &&
                        SameBinding(local, other, source.Entry) && SameBinding(local, other, source.Head) &&
                        source.Steps.All(step => SameBinding(local, other, step))))
                {
                    continue;
                }

                throw CilImage.Unsupported(_method, "Cannot map the live source variables to the CIL loop locals.");
            }

            locals[slot] = local;
            if (local.Symbol != null)
            {
                namedSlots[local.Symbol] = slot;
            }
        }

        // Native descriptors use an offset and a length. Preserve both slots
        // even for compiler temporaries whose contents are unconstrained.
        var slots = new List<LoopLocal?>();
        for (int i = 0; i < locals.Length; i++)
        {
            if (body.Locals[i].IsTuple && locals[i] == null)
            {
                slots.AddRange(Enumerable.Repeat<LoopLocal?>(null, body.Locals[i].Fields.Count));
            }
            else if (body.Locals[i].IsScalar || body.Locals[i].IsTuple || descriptors.Contains(i))
            {
                slots.Add(locals[i]);
                if (body.Locals[i].IsSpan && locals[i] == null)
                {
                    slots.Add(null);
                }
            }
        }

        source.NativeSlots = slots.ToArray();
        source.ManagedSlots = locals;
        return new LoopMapping(source, guard, locals);

        static bool SameBinding(LoopLocal first, LoopLocal second, State state) =>
            first.Read(state).Buffer is { } view && view == second.Read(state).Buffer;
    }

    private FrameState ArbitraryIteration(LoopMapping loop, CilBody body)
    {
        State head = loop.Source.Head.Fork();
        CilSlot[] locals = body.Locals.Select((type, i) =>
        {
            if (loop.Locals[i] is not { } symbol)
            {
                // Leave extra reference slots unavailable until assigned.
                return type.IsTuple ? InitialTuple(type, arbitrary: true) : type.IsScalar
                    ? (CilSlot)PushValue(FromStack(Z.MkBVConst(FreshName("cil.temp"), StackWidth(type.Element)), type.Element))
                    : default;
            }

            Value value = symbol.Read(head);
            return TypedSlot(value, type);
        }).ToArray();
        return new FrameState(head, CilArguments(head), locals)
        {
            Offset = loop.Guard
        };
    }

    private void MatchLoopState(FrameState frame, LoopMapping[] choices)
    {
        if (frame.Stack.Count != 0 || frame.PendingBlock != null)
        {
            throw CilImage.Unsupported(_method, "Expected an empty stack at the loop condition.");
        }

        BoolExpr Corresponds(LoopMapping loop, State source)
        {
            var facts = new List<BoolExpr> { source.Path, SameMemory(frame.State, source), SameScratch(frame.State, source) };
            foreach (IParameterSymbol argument in _method.Symbol.Parameters)
            {
                CilSlot actual = frame.Arguments[argument.Ordinal];
                Value expected = source.Bindings[argument];
                if (expected.Tuple != null)
                {
                    facts.Add(EqualValues(expected, new Value(Tuple: actual.Tuple)));
                }
                else if (actual.View != null)
                {
                    if (actual.View != expected.Buffer)
                    {
                        throw CilImage.Unsupported(_method, "Cannot rebind buffers at a loop boundary.");
                    }
                }
                else
                {
                    facts.Add(Z.MkEq(actual.Bits!, PushValue(expected)));
                }
            }

            for (int i = 0; i < loop.Locals.Length; i++)
            {
                if (loop.Locals[i] is not { } symbol)
                {
                    continue;
                }

                CilSlot actual = frame.Locals[i];
                Value expected = symbol.Read(source);
                if (expected.Bounds is { } bounds)
                {
                    facts.Add(SameBounds(bounds, actual, symbol.Type!.Value));
                }
                else if (expected.Tuple != null)
                {
                    facts.Add(EqualValues(expected, new Value(Tuple: actual.Tuple)));
                }
                else if (expected.Buffer is { } buffer)
                {
                    if (actual.View == null)
                    {
                        throw CilImage.Unsupported(_method, "Expected an initialized buffer local at the loop boundary.");
                    }

                    facts.Add(buffer.IsArray ? SameArray(buffer, actual.View) : SameView(buffer, actual.View));
                }
                else
                {
                    facts.Add(Z.MkEq(actual.Bits!, PushValue(expected)));
                }
            }

            return Z.MkAnd(facts.ToArray());
        }

        BoolExpr match = MatchTransition(frame.State, choices, (loop, state, _) => Corresponds(loop, state), out string phase);
        _prover.Prove(frame.State, match, "ZPH4002",
            $"CIL at IL_{frame.Offset:x4} can differ from the source {phase}.", choices[0].Source.Location,
            "Check the initializer, branch conditions, body and increment against the source.");
        _prover.ClearMemoryComparisons();
    }
}
