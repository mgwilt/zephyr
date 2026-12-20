using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;
using Zephyr.CSharp;

namespace Zephyr.Verification;

/// <summary>All solver interaction is scoped to one method. Only unsatisfiable negations discharge obligations.</summary>
internal sealed partial class Prover : IDisposable
{
    private readonly Solver _solver;
    private readonly Solver _bitVectors;
    private Solver? _linear;
    private readonly Solver? _printer;
    private readonly VerificationOptions _options;
    private readonly ZephyrCompilation _compilation;
    private readonly ZephyrCompilation? _reference;
    private readonly CancellationToken _cancellation;
    private readonly Dictionary<string, Value> _inputs = new(StringComparer.Ordinal);
    private readonly List<BitVecExpr> _loopIndices = [];
    private readonly List<MemoryComparison> _memoryComparisons = [];
    private readonly List<BoolExpr> _lemmaFacts = [];
    private readonly HashSet<BoolExpr> _discharged = [];
    private readonly CancellationTokenRegistration _registration;

    public Context Context { get; } = new();
    public List<ProofObligation> Obligations { get; } = [];
    public string Layer { get; set; } = "source";

    public Prover(ZephyrCompilation compilation, VerificationOptions options, CancellationToken cancellation,
        ZephyrCompilation? reference = null)
    {
        _compilation = compilation;
        _reference = reference;
        _options = options;
        _cancellation = cancellation;
        _solver = Context.MkSolver();
        using Tactic arithmetic = Context.MkTactic("qfbv");
        _bitVectors = Context.MkSolver(arithmetic);
        _printer = options.IncludeQueries ? Context.MkSolver() : null;
        using Params parameters = Context.MkParams();
        parameters.Add("timeout", checked((uint)options.TimeoutMilliseconds));
        _solver.Parameters = parameters;
        _bitVectors.Parameters = parameters;
        _registration = cancellation.Register(Context.Interrupt);
    }

    public void Track(string name, Value value) => _inputs[name] = value;
    public void Untrack(string name) => _inputs.Remove(name);

    public void TrackLoopIndex(BitVecExpr index) => _loopIndices.Add(index);

    // The C# compiler removes each proof call. Let the implementation
    // checks use the same fact only under the exact path on which we
    // discharged its preconditions. Never strengthen the input domain.
    public void RecordLemma(BoolExpr path, BoolExpr guarantee) =>
        _lemmaFacts.Add(Context.MkImplies(path, guarantee));

    private sealed record MemoryComparison(BoolExpr Path, Word Word, BitVecExpr Address, Expr Expected, Expr Actual);

    public void TrackMemory(BoolExpr path, Word word, BitVecExpr address, Expr expected, Expr actual) =>
        _memoryComparisons.Add(new MemoryComparison(path, word, address, expected, actual));

    public void ClearMemoryComparisons() => _memoryComparisons.Clear();

    public void Prove(State state, BoolExpr property, string code, string message, Location location,
        string? hint = null, Location? related = null, bool preferLinear = false, bool compareExits = false)
    {
        // A universally quantified goal can be checked at an arbitrary fresh index.
        // Instantiating the hypotheses at just that index weakens the premises. This
        // is sufficient for most prefix invariants. Only UNSAT proves anything here.
        BoolExpr path = WithAggregateFacts(state.Path);
        if (_lemmaFacts.Count != 0 && Layer is "cil" or "arm64" or "x64" or "linux-entry")
        {
            path = Context.MkAnd([path, .. _lemmaFacts]);
        }

        path = WithSearchFacts(path, property, out BitVecExpr[] searches);

        // In lockstep translation the source path occurs in the goal.
        // When a loop disappears, its exit path is a hypothesis instead
        // and we can specialize its invariants at observed positions.
        IndexedGoal? goal = null;
        BoolExpr reduced = property;
        bool instantiated = (compareExits || code is not ("ZPH4002" or "ZPH4003" or "ZPH5002")) &&
            TryInstantiate(path, property, searches, out reduced, out goal);
        bool composed = false;
        // Joint expansion keeps a distinct failure witness on each side
        // of a comparison. At source loop cuts translation needs the shared
        // induction hypothesis intact. Weakening it can exhaust the solver
        // budget and make the choice of archived formula timing-dependent.
        bool expandTranslation = compareExits ||
            _loopIndices.Count == 0 && code is "ZPH4002" or "ZPH4003" or "ZPH5002" or "ZPH5008";
        if (goal == null && (expandTranslation || code is "ZPH2009" or "ZPH2001" or "ZPH2008" or "ZPH3004") &&
            TryExpandPredicates(path, property, searches, out BoolExpr expanded))
        {
            // A guarded prefix invariant has several witnesses and no
            // single indexed goal. Its step still benefits from proving
            // equality of the current and observed offsets as integers.
            if (Check(expanded, code, message, location, out _, speculative: true,
                preferLinear: code == "ZPH2009" && _loopIndices.Count != 0) == Status.UNSATISFIABLE)
            {
                return;
            }

            composed = true;
        }

        if (instantiated &&
            Check(reduced, code, message, location, out _, speculative: true, goal,
                preferLinear: preferLinear) == Status.UNSATISFIABLE)
        {
            return;
        }

        // Restore every premise for a real counterexample. Negating the universal
        // conclusion leaves an existential index that can be read from the model.
        BoolExpr query = Context.MkAnd(path, Context.MkNot(goal?.Conclusion ?? property));
        if ((goal != null || composed || compareExits && instantiated) && TryShortBuffer(query, goal, out var example))
        {
            Obligations.Add(new ProofObligation(code, message, Map(location), "sat", Print(query), Layer));
            throw new VerificationFailure(code, message, location, hint, example, related);
        }

        if (Check(query, code, message, location, out Dictionary<string, string>? witness, goal: goal,
            preferLinear: preferLinear) == Status.SATISFIABLE)
        {
            throw new VerificationFailure(code, message, location, hint, witness, related);
        }
    }

    public SourceLocation Map(Location location)
    {
        SourceLocation position = _compilation.Map(location);
        return position == SourceLocation.None && _reference != null ? _reference.Map(location) : position;
    }

    private string? Print(BoolExpr assertion)
    {
        if (_printer == null)
        {
            return null;
        }

        _printer.Push();
        _printer.Assert(assertion);
        string query = _printer.ToString();
        _printer.Pop();
        return query;
    }

    private Status Check(BoolExpr assertion, string kind, string message, Location location,
        out Dictionary<string, string>? witness, bool speculative = false, IndexedGoal? goal = null, bool preferLinear = false)
    {
        witness = null;
        _cancellation.ThrowIfCancellationRequested();
        // Simplification can reorder commutative operands using transient AST
        // identifiers. Archive the deterministic pre-simplification formula.
        string? query = Print(assertion);

        BoolExpr simplified = (BoolExpr)assertion.Simplify();
        // Closed over the same Z3 context, including all path assumptions.
        // Report and archive every goal even when another layer proved the
        // identical formula. Never reuse models, timeouts or partial checks.
        if (simplified.IsFalse || _discharged.Contains(simplified))
        {
            Obligations.Add(new ProofObligation(kind, message, Map(location), "unsat", query, Layer));
            return Status.UNSATISFIABLE;
        }

        // Decoded machine expressions contain bit slices, flags and spill
        // values. The direct bit-vector query is cheaper there, except
        // for ordering element addresses in a variable-length transfer.
        // For an aggregate postcondition, the induction hypothesis and
        // prefix equation can be sufficient even when each observed Sum
        // or CountOf is treated as an otherwise unconstrained integer.
        // At an arbitrary index, simplification expands the writes in a
        // lambda store. Congruence of reads and linear arithmetic can then
        // establish a shifted copy even when the two slices overlap.
        // At the induction step, the copy or fill has extended the
        // prefix by one element. Use the same reduction to relate the
        // new address to the arbitrary position in the old prefix.
        // A conditional frame property, such as !copied || UnchangedFrom,
        // has the same address arithmetic after predicate expansion.
        bool indexed = goal != null && kind == "ZPH2009" ||
            speculative && kind == "ZPH2001" && _loopIndices.Count == 0;
        bool bounds = kind is "ZPH2005" or "ZPH2011" && _loopIndices.Count == 0 && _aggregateFacts.Count == 0;
        bool scalar = !speculative && _quantifiedViews.Count == 0 &&
            (kind == "ZPH2001" || kind is "ZPH2002" or "ZPH2003" && _aggregateFacts.Count == 0);
        bool managed = Layer is not ("arm64" or "x64" or "linux-entry");
        if ((preferLinear || managed && (indexed || bounds || scalar)) &&
            ProveLinear(preferLinear || indexed || bounds ? simplified : assertion))
        {
            _discharged.Add(simplified);
            Obligations.Add(new ProofObligation(kind, message, Map(location), "unsat", query, Layer));
            return Status.UNSATISFIABLE;
        }

        // Checked arithmetic over scalars benefits from bit-vector-specific
        // preprocessing. Keep arrays, functions and quantifiers on the general
        // solver. Both paths require the identical unsatisfiability result.
        // A fresh solver can substitute accumulator equalities and simplify
        // offsets in straight-line slice proofs before bit-vector lowering.
        // A search can replace an entire source loop. Its quantified
        // absence condition benefits from fresh preprocessing even when
        // the source proof still has an arbitrary loop index.
        bool preprocess = _aggregateFacts.Count != 0 || speculative && (_loopIndices.Count == 0 || _searches.Count != 0) &&
            (goal != null || kind is "ZPH2001" or "ZPH5002");
        using Solver? standalone = preprocess ? Context.MkSolver() : null;
        Solver solver = standalone ?? (kind == "ZPH2003" && IsBitVectorFormula(simplified) ? _bitVectors : _solver);
        if (standalone != null)
        {
            using Params parameters = Context.MkParams();
            parameters.Add("timeout", checked((uint)_options.TimeoutMilliseconds));
            standalone.Parameters = parameters;
        }
        else
        {
            solver.Push();
        }

        try
        {
            solver.Assert(simplified);
            Status status = solver.Check();
            _cancellation.ThrowIfCancellationRequested();
            if (speculative && status != Status.UNSATISFIABLE)
            {
                return status;
            }

            string outcome = status switch
            {
                Status.UNSATISFIABLE => "unsat",
                Status.SATISFIABLE => "sat",
                _ => "unknown"
            };
            Obligations.Add(new ProofObligation(kind, message, Map(location), outcome, query, Layer));
            if (status == Status.UNKNOWN)
            {
                throw new VerificationFailure("ZPH1005",
                    $"The solver could not decide {Layer} obligation {kind} ({solver.ReasonUnknown}). {message}",
                    location, "Simplify the expression, supply a loop invariant, or increase the per-query timeout.");
            }

            if (status == Status.UNSATISFIABLE)
            {
                _discharged.Add(simplified);
            }

            witness = status == Status.SATISFIABLE && kind != "domain" ? DescribeModel(solver, goal) : null;
            return status;
        }
        finally
        {
            if (standalone == null)
            {
                solver.Pop();
            }
        }
    }

    private bool ProveLinear(BoolExpr assertion)
    {
        if (LinearArithmetic.Encode(assertion) is not { } reduced)
        {
            return false;
        }

        if (_linear == null)
        {
            _linear = Context.MkSolver();
            using Params parameters = Context.MkParams();
            parameters.Add("timeout", (uint)Math.Min(100, _options.TimeoutMilliseconds));
            _linear.Parameters = parameters;
        }

        _linear.Push();
        try
        {
            _linear.Assert(reduced);
            Status status = _linear.Check();
            _cancellation.ThrowIfCancellationRequested();
            return status == Status.UNSATISFIABLE;
        }
        finally
        {
            _linear.Pop();
        }
    }

    internal static bool IsBitVectorFormula(BoolExpr assertion)
    {
        var visited = new HashSet<Expr>();
        var pending = new Stack<Expr>();
        pending.Push(assertion);
        while (pending.TryPop(out Expr? term))
        {
            // Numerals have a dedicated AST kind and no child expressions.
            if (!visited.Add(term) || term is BitVecNum)
            {
                continue;
            }

            if (term is not (BoolExpr or BitVecExpr) || !term.IsApp ||
                !term.IsConst && term.FuncDecl.DeclKind == Z3_decl_kind.Z3_OP_UNINTERPRETED)
            {
                return false;
            }

            foreach (Expr child in term.Args)
            {
                pending.Push(child);
            }
        }

        return true;
    }

    public void Dispose()
    {
        _registration.Dispose();
        _printer?.Dispose();
        _linear?.Dispose();
        _bitVectors.Dispose();
        _solver.Dispose();
        Context.Dispose();
    }
}
