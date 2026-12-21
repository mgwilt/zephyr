using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private sealed class Expansion(int budget)
    {
        public int Remaining { get; set; } = budget;
        public HashSet<MethodContract> Active { get; } = [];
    }

    private bool _hasOrdinaryCalls;
    private Expansion? _expansion;

    // A modular call may deliberately leave some behavior unspecified. Its
    // abstract result cannot serve as the reference for inlined machine code.
    // First discharge the ordinary caller obligations using contracts alone.
    // Then obtain an additional reference by executing the actual bound bodies.
    public MethodVerifier NativeReference()
    {
        if (!_hasOrdinaryCalls)
        {
            return this;
        }

        _prover.Layer = "expanded-source";
        var expanded = new MethodVerifier(_compilation, _method, _contracts, _prover, _options, _cancellation)
        {
            _expansion = new Expansion(_options.MaxPaths),
            _symbolPrefix = "$expanded."
        };
        expanded.Verify();
        if (_sourceLoops.Count != expanded._sourceLoops.Count)
        {
            throw NativeFailure("Expansion changed the number of loop heads.");
        }

        for (int i = 0; i < _sourceLoops.Count; i++)
        {
            // This only proposes a correspondence. The instruction verifier
            // checks the entry and every back edge against the expanded path.
            expanded._sourceLoops[i].NativeSlots = _sourceLoops[i].NativeSlots;
        }

        return expanded;
    }

    private MethodVerifier(MethodVerifier caller, MethodContract method, State entry)
        : this(caller._compilation, method, caller._contracts, caller._prover, caller._options, caller._cancellation)
    {
        _expansion = caller._expansion;
        _symbolPrefix = caller.FreshName("inline") + ".";
        _entry = entry;
    }

    private Value ExecuteInline(MethodContract callee, State caller, State entry, Location location)
    {
        if (!callee.NoAlloc || !callee.Total || _expansion!.Remaining-- <= 0 ||
            _expansion.Active.Count >= 64 || !_expansion.Active.Add(callee) ||
            callee.Model.GetOperation(callee.Declaration, _cancellation) is not IMethodBodyOperation method ||
            (method.BlockBody ?? method.ExpressionBody) is not { } body ||
            body.Descendants().OfType<ILoopOperation>().Any() ||
            CilImage.ParameterType(callee.Symbol.ReturnType) is not ({ IsScalar: true } or { IsTuple: true }))
        {
            throw NativeFailure($"Cannot expand '{callee.Name}'. Use loop-free Total, NoAlloc helpers without recursion.");
        }

        // The call site already proved the preconditions and checked permissions.
        // Keep the shared store, with just the callee's own arguments in scope.
        var arguments = callee.Symbol.Parameters.Select(p => entry.Bindings[p]).ToArray();
        entry.Bindings.Clear();
        entry.Moved = entry.Moved.Clear();
        entry.Loans = [];
        entry.Enumeration = null;
        foreach (IParameterSymbol parameter in callee.Symbol.Parameters)
        {
            Value argument = arguments[parameter.Ordinal];
            entry.Bindings.Add(parameter, argument.Buffer is { } view
                ? Value.View(view with { Borrower = null }) : argument);
        }

        var child = new MethodVerifier(this, callee, entry);
        child.CheckSpecificationPositions(method);
        child.CheckExclusive(callee, entry, callSite: null);
        child.PrepareEffects();
        List<State> exits = child.ExecuteSequence(body.Operations.Skip(callee.Clauses.Length), [entry.Fork()]);
        foreach (State exit in exits)
        {
            if (!callee.Symbol.ReturnsVoid)
            {
                throw NativeFailure($"A path through '{callee.Name}' has no return.");
            }

            child.CheckExit(exit, null, location);
        }

        _expansion.Active.Remove(callee);
        _hasBulkWrite |= child._hasBulkWrite;
        _hasSpanComparison |= child._hasSpanComparison;
        _hasSpanSearch |= child._hasSpanSearch;
        List<SourceReturn> returns = child._sourceReturns;
        if (returns.Count == 0)
        {
            throw NativeFailure($"No normal return in '{callee.Name}'.");
        }

        BoolExpr covered = Z.MkOr(returns.Select(r => r.Path).ToArray());
        _prover.Prove(caller, covered, "ZPH5002", $"A call to '{callee.Name}' can lack an expanded return.", location);

        // Each return path starts with the caller's path. The value is
        // observable only under that assumption, so factor it out of the
        // selects. In particular do not embed the caller's quantified loop
        // invariants under every field of a tuple returned by a helper.
        BoolExpr[] conditions = returns.Skip(1)
            .Select(r => (BoolExpr)r.Path.Substitute(caller.Path, Z.MkTrue())).ToArray();
        if (callee.HasWrites)
        {
            foreach (Word element in caller.Memory.Keys.ToArray())
            {
                caller.Memory[element] = Merge(state => state.Memory[element]);
            }

            // Only the caller's allocations can remain observable. Stack
            // arguments must already be initialized at the call boundary.
            for (int slot = 0; slot < caller.StackBuffers.Count; slot++)
            {
                caller.StackBuffers[slot] = caller.StackBuffers[slot] with
                {
                    Cells = Merge(state => state.StackBuffers[slot].Cells)
                };
            }

            ArrayExpr Merge(Func<State, ArrayExpr> storage)
            {
                ArrayExpr memory = storage(returns[0].State);
                for (int i = 1; i < returns.Count; i++)
                {
                    memory = (ArrayExpr)Z.MkITE(conditions[i - 1], storage(returns[i].State), memory);
                }

                return memory;
            }
        }

        if (callee.Symbol.ReturnsVoid)
        {
            return default;
        }

        Value value = returns[0].Result!.Value;
        for (int i = 1; i < returns.Count; i++)
        {
            value = SelectValue(conditions[i - 1], returns[i].Result!.Value, value, location);
        }

        return value;
    }
}
