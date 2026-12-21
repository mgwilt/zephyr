using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;
using Zephyr.CSharp;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private readonly ZephyrCompilation _compilation;
    private readonly MethodContract _method;
    private readonly IReadOnlyDictionary<IMethodSymbol, MethodContract> _contracts;
    private readonly Prover _prover;
    private readonly Arithmetic _numbers;
    private readonly VerificationOptions _options;
    private readonly CancellationToken _cancellation;
    private readonly List<BufferView> _writes = [];
    private readonly List<BufferView> _arrays = [];
    private readonly Dictionary<Word, ArrayExpr> _initialMemory = [];
    private readonly List<(Clause Clause, ITypeSymbol Type, BoolExpr Condition)> _exceptions = [];
    private readonly State _entry;
    private bool _hasReturn;
    private Value? _measure;
    private BufferView? _borrow;
    // The SMT-LIB writer introduces let bindings named a!1, a!2, ...
    // A C# argument named "a" must never be captured by one of them.
    private string _symbolPrefix = "program.";
    private int _nextId;
    private int _paths;

    private Context Z => _prover.Context;
    public HashSet<string> Dependencies { get; } = new(StringComparer.Ordinal);

    // A non-null frame means expressions must be pure. Postconditions evaluate parameters
    // in the original binding environment and memory in the final store.
    private sealed record Frame(State Entry, bool AllowOld = false, Value? Result = null, bool InOld = false);

    public MethodVerifier(ZephyrCompilation compilation, MethodContract method,
        IReadOnlyDictionary<IMethodSymbol, MethodContract> contracts, Prover prover,
        VerificationOptions options, CancellationToken cancellation)
    {
        _compilation = compilation;
        _method = method;
        _contracts = contracts;
        _prover = prover;
        _numbers = new Arithmetic(prover);
        _options = options;
        _cancellation = cancellation;
        _entry = new State(Z.MkTrue());
    }

    public void Verify()
    {
        IMethodSymbol symbol = _method.Symbol;
        if (_method.IsLemma)
        {
            CheckLemma(_method);
        }

        if (!symbol.IsStatic || symbol.IsAsync || symbol.IsGenericMethod || symbol.ContainingType.IsGenericType ||
            symbol.ReturnsByRef || symbol.ReturnsByRefReadonly || symbol.IsPartialDefinition || symbol.IsConditional && !_method.IsLemma ||
            symbol.Parameters.Any(p => p.RefKind != RefKind.None || p.IsParams) ||
            (!symbol.ReturnsVoid && !IsScalar(symbol.ReturnType) && !ProductShape.IsProduct(symbol.ReturnType) && !IsSpan(symbol.ReturnType)) ||
            _method.Model.GetOperation(_method.Declaration, _cancellation) is not IMethodBodyOperation body ||
            (body.BlockBody ?? body.ExpressionBody) is not { } block)
        {
            throw new VerificationFailure("ZPH1002", "Expected a concrete static method with value parameters and a scalar, tuple, record, borrowed span or void result.",
                _method.Location, "Use a non-generic synchronous method. Pass a span to modify caller-owned storage.");
        }

        CheckSpecificationPositions(body);
        if (_method.IsRefinement && (!_method.IsModel || symbol.ReturnType.SpecialType != SpecialType.System_Boolean ||
            symbol.Parameters.Length == 0 || symbol.Parameters.Any(p => !IsScalar(p.Type) && !ProductShape.IsProduct(p.Type)) ||
            symbol.ContainingType.GetMembers(symbol.Name).Length != 1 || !_method.Clauses.IsEmpty))
        {
            throw new VerificationFailure("ZPH1015", "Invalid named refinement declaration.", _method.Location,
                DiagnosticHelp.Explain("ZPH1015"));
        }

        if (_method.IsModel)
        {
            CheckModel(_method);
        }

        PrepareContract();
        State state = _entry.Fork();
        if (_method.Definition is { } definition)
        {
            CheckExit(state, Eval(definition, state, new Frame(_entry)), definition.Syntax.GetLocation());
            return;
        }

        VerifyBody(block, state);
        if (_method.DependsOn is { } dependency && _expansion == null)
        {
            VerifyDependency(block, dependency);
        }
    }

    private void VerifyBody(IBlockOperation block, State state)
    {
        IMethodSymbol symbol = _method.Symbol;
        List<State> exits = ExecuteSequence(block.Operations.Skip(_method.Clauses.Length), [state]);
        foreach (State exit in exits)
        {
            if (!symbol.ReturnsVoid)
            {
                throw new VerificationFailure("ZPH1002", "An exit has no verified result.", _method.Location);
            }

            CheckExit(exit, null, _method.Location);
        }

        // Throw-only implementations still publish their guarantees to callers.
        // Check the vocabulary and scoping even when no return path reaches them.
        if (!_hasReturn && _method.OfKind("Ensures").Any())
        {
            Value? result = symbol.ReturnsVoid ? null :
                _borrow != null ? Value.View(_borrow) : FreshValue(symbol.ReturnType, "unreachable", _method.Location);
            State unreachable = _entry.Fork(Z.MkFalse());
            foreach (Clause clause in _method.OfKind("Ensures"))
            {
                Eval(clause.Expression, unreachable, new Frame(_entry, true, result));
            }
        }
    }

    private void PrepareContract()
    {
        PrepareInputs();
        // A public guard must establish the domain. Start it with just
        // the representation constraints shared by all CLR inputs.
        if (_method.CheckedEntryPoint && _options.CheckIntermediateLanguage)
        {
            _guardInput = _entry.Fork();
        }

        AssumeRequirements();
        _prover.RequireConsistent(_entry, _method.Location);
        PrepareEffects();
    }

    private void PrepareInputs()
    {
        foreach (IParameterSymbol parameter in _method.Symbol.Parameters)
        {
            Value value = CreateInput(parameter);
            _entry.Bindings.Add(parameter, value);
            _prover.Track(_witnessPrefix + parameter.Name, value.Buffer is { } view
                ? Value.View(view with { Snapshot = _entry.Storage(view) }) : value);
        }
    }

    private void AssumeRequirements()
    {
        CheckExclusive(_method, _entry, callSite: null);
        foreach (Clause clause in _method.OfKind("Requires"))
        {
            BoolExpr condition = Eval(clause.Expression, _entry, new Frame(_entry)).Condition;
            Assume(_entry, condition);
        }
    }

    private void PrepareEffects()
    {
        _borrow = BorrowedView(_method, _entry);
        foreach (Clause clause in _method.OfKind("Modifies"))
        {
            if (_method.Pure || ElementType(clause.Expression.Type) == null || clause.Expression.Type!.Name == "ReadOnlySpan" ||
                Eval(clause.Expression, _entry, new Frame(_entry)).Buffer is not { Snapshot: null } buffer)
            {
                throw new VerificationFailure("ZPH2011", "Modifies requires a writable buffer or slice on a non-pure method.", clause.Location);
            }

            _writes.Add(buffer);
        }

        foreach (Clause clause in _method.OfKind("Decreases"))
        {
            if (_measure != null)
            {
                throw new VerificationFailure("ZPH1011", "Specify a single recursion measure.", clause.Location);
            }

            _measure = Eval(clause.Expression, _entry, new Frame(_entry));
            CheckMeasure(_entry, _measure.Value, clause.Location);
        }

        foreach (Clause clause in _method.OfKind("ThrowsWhen"))
        {
            if (_method.NoThrow || _method.NoAlloc)
            {
                throw new VerificationFailure("ZPH2012", "The declared exception conflicts with the method's effect guarantees.", clause.Location);
            }

            ITypeSymbol type = clause.Call.TargetMethod.TypeArguments[0];
            BoolExpr condition = Eval(clause.Expression, _entry, new Frame(_entry)).Condition;
            foreach (var previous in _exceptions)
            {
                if (!SymbolEqualityComparer.Default.Equals(previous.Type, type))
                {
                    _prover.Prove(_entry, Z.MkNot(Z.MkAnd(previous.Condition, condition)), "ZPH2012",
                        $"This input can require both '{previous.Type.Name}' and '{type.Name}'.", clause.Location,
                        "Make the conditions for different exception types disjoint.", previous.Clause.Location);
                }
            }

            _exceptions.Add((clause, type, condition));
        }

        CheckExceptionalClauses();
    }

    // Check placement independently of reachability. In particular, an Ensures
    // after a return would otherwise be silently omitted by both C# and the proof.
    private void CheckSpecificationPositions(IMethodBodyOperation body)
    {
        foreach (IInvocationOperation call in body.Descendants().OfType<IInvocationOperation>())
        {
            if (IsLemmaCall(call) && call.Parent is not IExpressionStatementOperation)
            {
                throw InvalidLemma(call.Syntax.GetLocation(), "A lemma call must be a standalone statement.");
            }

            if (!MethodContract.IsMarker(call.TargetMethod))
            {
                continue;
            }

            string name = call.TargetMethod.Name;
            if (call.TargetMethod.ReturnsVoid)
            {
                if (name == "Prove")
                {
                    CheckProofTarget(call);
                    continue;
                }

                if (name == "Refine")
                {
                    RegisterRefinement(call);
                    continue;
                }

                if (name == "RequiresRefinement" &&
                    _method.Clauses.Any(c => c.Call.Syntax.Span == call.Syntax.Span))
                {
                    RegisterParameterRefinement(call);
                    continue;
                }

                if (name == "Ghost")
                {
                    RegisterGhost(call);
                    continue;
                }

                if (name is "Borrow" or "Move")
                {
                    OwnershipDeclaration(call);
                    continue;
                }

                if (call.Parent is IExpressionStatementOperation statement &&
                    (name == "Assert" || _method.Clauses.Any(clause => clause.Call.Syntax.Span == call.Syntax.Span) ||
                     (name is "Invariant" or "Decreases" && statement.Parent is IBlockOperation { Parent: ILoopOperation } block &&
                      block.Operations.TakeWhile(item => item != statement).All(IsLoopMarker))))
                {
                    continue;
                }
            }
            else
            {
                if (name == "Bind" && (call.Parent is not IArgumentOperation
                    { Parent: IInvocationOperation { TargetMethod.Name: "Ghost" } ghost } ||
                    !MethodContract.IsMarker(ghost.TargetMethod)))
                {
                    throw InvalidGhost(call, "Bind must be the sole argument to Ghost.");
                }

                IOperation? ancestor = call.Parent;
                while (ancestor != null && (ancestor is not IInvocationOperation candidate ||
                    !candidate.TargetMethod.ReturnsVoid || !(MethodContract.IsMarker(candidate.TargetMethod) || IsLemmaCall(candidate))))
                {
                    ancestor = ancestor.Parent;
                }

                if (ancestor is IInvocationOperation enclosing)
                {
                    string owner = IsLemmaCall(enclosing) ? "Lemma" : enclosing.TargetMethod.Name;
                    bool post = owner is "Ensures" or "EnsuresOnThrow" or "Invariant" or "Assert" or "Ghost" or "Lemma" or "Refine";
                    if ((name is not ("CountOf" or "Sum" or "Old" or "UnchangedFrom") || post) &&
                        (name != "Iteration" || owner is "Invariant" or "Decreases" or "Assert" or "Ghost" or "Lemma" &&
                            call.Syntax.Ancestors().OfType<ForEachStatementSyntax>().Any()) &&
                        (name != "Result" || (owner == "Ensures" &&
                            SymbolEqualityComparer.Default.Equals(_method.Symbol.ReturnType, call.TargetMethod.TypeArguments[0]))))
                    {
                        continue;
                    }
                }
            }

            throw new VerificationFailure("ZPH1003", $"'{name}' is not valid in this position.", call.Syntax.GetLocation(),
                "Put method clauses first, loop annotations at the loop head and ghost expressions inside specifications.");
        }

        CheckGhostReferences(body);

        static bool IsLoopMarker(IOperation statement) =>
            statement is IExpressionStatementOperation { Operation: IInvocationOperation invocation } &&
            MethodContract.IsMarker(invocation.TargetMethod) && invocation.TargetMethod.Name is "Invariant" or "Decreases";
    }

    private void CheckExit(State state, Value? result, Location location, bool fromCil = false)
    {
        _hasReturn = true;
        result = result?.WithNames(_method.Symbol.ReturnType);
        if (!fromCil && (_options.CheckIntermediateLanguage || _method.DependsOn != null))
        {
            _sourceReturns.Add(new SourceReturn(state.Fork(), result));
        }

        if (result.HasValue)
        {
            _prover.Track("$result", result.Value);
        }

        State exit = WithEntryBindings(_entry, state);
        if (_borrow != null)
        {
            CheckBorrow(state, result, location);
        }

        foreach (var exception in _exceptions)
        {
            _prover.Prove(state, Z.MkNot(exception.Condition), "ZPH2012", "The contract requires an exception on this path.",
                location, "Match the declared exceptional case.", exception.Clause.Location);
        }

        foreach (Clause clause in _method.OfKind("Ensures"))
        {
            BoolExpr property = Eval(clause.Expression, exit, new Frame(_entry, true, result)).Condition;
            _prover.Prove(state, property, "ZPH2001",
                $"The postcondition may fail: {_compilation.OriginalText(clause.Expression.Syntax)}", location,
                "Inspect the returned value and the counterexample. Keep the specification fixed.", clause.Location,
                preferLinear: fromCil && _hasBulkWrite);
        }

        _prover.Untrack("$result");
    }

    private static State WithEntryBindings(State entry, State state)
    {
        State result = state.Fork();
        foreach ((ISymbol symbol, Value value) in entry.Bindings)
        {
            result.Bindings[symbol] = value;
        }

        return result;
    }

    private static bool IsScalar(ITypeSymbol? type) =>
        Word.From(type) != null || type?.SpecialType == SpecialType.System_Boolean;

    private Value FreshValue(ITypeSymbol type, string name, Location location)
    {
        if (type is INamedTypeSymbol tuple && ProductShape.IsProduct(type))
        {
            return new Value(Tuple: new TupleValue([.. ProductShape.Get(tuple)!.Fields.Select(field =>
                FreshValue(field.Type, name + "." + field.Name, location))], tuple));
        }

        if (type.SpecialType == SpecialType.System_Boolean)
        {
            return Value.Boolean(Z.MkBoolConst(FreshName(name)));
        }

        if (Word.From(type) is { } word)
        {
            return Value.Number(Z.MkBVConst(FreshName(name), word.Width), word);
        }

        throw new VerificationFailure("ZPH1002", $"Type '{type}' is outside the verified value subset.", location);
    }

    private string FreshName(string label) => $"{_symbolPrefix}{label}!{_nextId++}";

    private void Assume(State state, BoolExpr fact) => state.Path = Z.MkAnd(state.Path, fact);

    private void CheckMeasure(State state, Value measure, Location location)
    {
        if (measure.Type is not { } word)
        {
            throw new VerificationFailure("ZPH1011", "A termination measure must be an integer.", location);
        }

        if (word.Signed)
        {
            _prover.Prove(state, Z.MkBVSGE(measure.Bits, Z.MkBV(0, word.Width)), "ZPH2010",
                "The termination measure can be negative.", location);
        }
    }

    private void CheckProgress(State state, Value before, Value after, Location location)
    {
        if (before.Type != after.Type || before.Type is null)
        {
            throw new VerificationFailure("ZPH1011", "The termination measure changed type.", location);
        }

        CheckMeasure(state, after, location);
        _prover.Prove(state, Z.MkBVULT(after.Bits, before.Bits), "ZPH2010",
            "The termination measure may not decrease.", location,
            "Choose a nonnegative integer that strictly decreases on every iteration or recursive call.");
    }
}
