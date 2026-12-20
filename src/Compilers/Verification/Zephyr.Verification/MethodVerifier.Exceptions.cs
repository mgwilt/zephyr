using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // Exceptional and normal exits have distinct observable results. In
    // particular a permitted write before a throw still needs to match C#.
    private sealed record ExceptionCall(string Type, int Arity, string? First = null, string? Second = null);

    private readonly List<(State State, ExceptionCall Call, Location Location)> _sourceThrows = [];

    private void CheckExceptionalClauses()
    {
        foreach (Clause clause in _method.OfKind("EnsuresOnThrow"))
        {
            ITypeSymbol type = clause.Call.TargetMethod.TypeArguments[0];
            if (!_exceptions.Any(e => SymbolEqualityComparer.Default.Equals(type, e.Type)))
            {
                throw new VerificationFailure("ZPH2012",
                    $"No declared throw condition matches the exceptional postcondition for '{type.Name}'.",
                    clause.Location, "Declare a ThrowsWhen clause for the same exact exception type.");
            }

            // Validate the language even for an unreachable throw condition.
            // This pass cannot assume anything about the final store.
            Eval(clause.Expression, _entry.Fork(Z.MkFalse()), new Frame(_entry, true));
        }
    }

    private void CheckExceptionalPostconditions(ITypeSymbol type, State state, Location location)
    {
        foreach (Clause clause in _method.OfKind("EnsuresOnThrow"))
        {
            if (SymbolEqualityComparer.Default.Equals(type, clause.Call.TargetMethod.TypeArguments[0]))
            {
                State exit = WithEntryBindings(_entry, state);
                BoolExpr promise = Eval(clause.Expression, exit, new Frame(_entry, true)).Condition;
                _prover.Prove(state, promise, "ZPH2020",
                    $"Throwing '{type.Name}' can violate '{_compilation.OriginalText(clause.Expression.Syntax)}'.",
                    location, DiagnosticHelp.Explain("ZPH2020"), clause.Location);
            }
        }
    }

    private void CheckThrow(IThrowOperation error, State state)
    {
        IOperation? exception = error.Exception;
        if (exception is IConversionOperation { OperatorMethod: null } conversion)
        {
            exception = conversion.Operand;
        }

        if (exception is not IObjectCreationOperation
            {
                Arguments.Length: <= 2, Initializer: null, Type: { ContainingType: null } type,
                Constructor: { } constructor
            } creation || !MethodContract.IsFrameworkType(type) ||
            constructor.Parameters.Length != creation.Arguments.Length ||
            creation.Arguments.Any(a => a.Parameter?.Type.SpecialType != SpecialType.System_String ||
                !a.Value.ConstantValue.HasValue || a.Value.ConstantValue.Value is not (null or string)))
        {
            throw VerificationFailure.Unsupported(error,
                "Throw a framework exception with at most two constant string arguments.");
        }

        string?[] arguments = new string?[2];
        foreach (IArgumentOperation argument in creation.Arguments)
        {
            arguments[argument.Parameter!.Ordinal] = (string?)argument.Value.ConstantValue.Value;
        }

        Location location = error.Syntax.GetLocation();
        BoolExpr allowed = Z.MkOr(_exceptions.Where(e => SymbolEqualityComparer.Default.Equals(e.Type, type))
            .Select(e => e.Condition).ToArray());
        _prover.Prove(state, allowed, "ZPH2012", $"This path can throw '{type.Name}'.", location,
            "Eliminate the failing path or specify its exact exceptional behavior with ThrowsWhen.");
        CheckExceptionalPostconditions(type, state, location);
        if (_options.CheckIntermediateLanguage)
        {
            _sourceThrows.Add((state.Fork(),
                new ExceptionCall(type.ToDisplayString(), creation.Arguments.Length, arguments[0], arguments[1]), location));
        }
    }
}
