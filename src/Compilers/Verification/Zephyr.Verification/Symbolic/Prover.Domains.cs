using System;
using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class Prover
{
    public void RequireConsistent(State state, Location location)
    {
        BoolExpr path = WithSearchFacts(state.Path, null, out _);
        if (TryUniformDomain(path, location))
        {
            return;
        }

        Status status = Check(path, "domain", "The input domain has a witness.", location, out _);
        if (status == Status.UNSATISFIABLE)
        {
            throw new VerificationFailure("ZPH1004", "The preconditions exclude every input.", location,
                "Check the range endpoints and conflicting preconditions. A vacuous proof is refused.");
        }
    }

    // Satisfiability here establishes existence only. Every other check
    // keeps the original symbolic inputs, including possible aliasing.
    private bool TryUniformDomain(BoolExpr path, Location location)
    {
        if (!_hasPair)
        {
            return false;
        }

        var symbols = new List<Expr>();
        var choices = new List<Expr>();
        var stores = new HashSet<ArrayExpr>();
        BitVecExpr position = Context.MkBVConst("proof.region", 64);
        int slot = 0;
        foreach (Value value in _inputs.Values)
        {
            if (value.Buffer is not { Snapshot: { } memory } buffer)
            {
                continue;
            }

            if (!Free(memory) || !Free(buffer.Base))
            {
                return false;
            }

            // Reserve 2^32 abstract element addresses per view. Every
            // legal Int32 extent fits. Index the shared array by the high
            // word alone, giving each input one arbitrary constant value.
            // A nonempty view also needs a nonzero native address.
            slot++;
            symbols.Add(buffer.Base);
            choices.Add(Context.MkBV((ulong)slot << 32, 64));
            if (stores.Add(memory))
            {
                FuncDecl fill = Context.MkFuncDecl($"proof.fill.{stores.Count}",
                    Context.MkBitVecSort(32), Context.MkBitVecSort(buffer.Element.Width));
                symbols.Add(memory);
                choices.Add(Context.MkLambda([position], fill.Apply(Context.MkExtract(63, 32, position))));
            }
        }

        if (slot < 2)
        {
            return false;
        }

        BoolExpr candidate = (BoolExpr)path.Substitute([.. symbols], [.. choices]);
        using Solver solver = Context.MkSolver();
        using Params bounds = Context.MkParams();
        bounds.Add("timeout", (uint)Math.Min(_options.TimeoutMilliseconds, 500));
        solver.Parameters = bounds;
        solver.Assert((BoolExpr)candidate.Simplify());
        Status status = solver.Check();
        _cancellation.ThrowIfCancellationRequested();
        if (status != Status.SATISFIABLE)
        {
            return false;
        }

        Obligations.Add(new ProofObligation("domain", "Separate, uniformly filled buffers witness the input domain.",
            Map(location), "sat", Print(candidate), Layer));
        return true;

        static bool Free(Expr term) => term.IsConst && term.FuncDecl.DeclKind == Z3_decl_kind.Z3_OP_UNINTERPRETED;
    }
}
