using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // Evaluate the collection exactly once. The hidden counter and captured
    // descriptor survive induction. Each element is read from the current
    // store, so writes through an alias can affect later iterations.
    private ILocalSymbol BeginEnumeration(IForEachLoopOperation loop, State state)
    {
        if (loop is not
            {
                IsAsynchronous: false,
                LoopControlVariable: IVariableDeclaratorOperation { Symbol.RefKind: RefKind.None } local,
                Syntax: ForEachStatementSyntax syntax
            })
        {
            throw VerificationFailure.Unsupported(loop, "Use a synchronous foreach loop with a by-value element.");
        }

        IOperation source = loop.Collection is IConversionOperation { IsImplicit: true } conversion
            ? conversion.Operand : loop.Collection;
        ForEachStatementInfo info = _method.Model.GetForEachStatementInfo(syntax);
        if (source.Type == null || ElementType(source.Type) == null || !info.ElementConversion.IsIdentity ||
            !SymbolEqualityComparer.Default.Equals(local.Symbol.Type, info.ElementType))
        {
            throw VerificationFailure.Unsupported(loop, "Use the original element type of an integral array or span.");
        }

        BufferView view = GetBuffer(Eval(source, state), source);
        RequirePresent(state, view, source.Syntax.GetLocation());
        state.Enumeration = new Enumeration(view, source.Type, Z.MkBV(0, 32), state.Enumeration);
        return local.Symbol;
    }

    private void BindElement(State state, ILocalSymbol variable, Location location)
    {
        Enumeration current = state.Enumeration!;
        CheckIndex(state, current.View, Value.Number(current.Index, Word.Int32), location);
        CheckLoanAccess(state, current.View, location, write: false, current.Index);
        RequireInitialized(state, current.View, location, current.Index);
        BitVecExpr element = Read(state, current.View, current.Index);
        state.Bindings[variable] = Value.Number(element, current.View.Element);
    }

    private void AdvanceEnumeration(State step, ILocalSymbol variable, Location location)
    {
        Enumeration current = step.Enumeration!;
        Value next = _numbers.Binary(step, BinaryOperatorKind.Add, Value.Number(current.Index, Word.Int32),
            _numbers.Constant(1, Word.Int32), true, location);
        step.Enumeration = current with { Index = next.Bits };
        step.Bindings.Remove(variable);
    }

    // If failure returns immediately, try the universal postcondition on
    // the prefix already visited. Entry and preservation still require proofs.
    private List<InferredInvariant> InferEnumeration(BufferView view, IOperation body)
    {
        var inferred = new List<InferredInvariant>();
        if (body is IConditionalOperation
            {
                WhenTrue: IReturnOperation or IBlockOperation { Operations: [IReturnOperation] },
                WhenFalse: null
            })
        {
            foreach (IInvocationOperation predicate in _method.OfKind("Ensures")
                .SelectMany(c => c.Expression.DescendantsAndSelf().OfType<IInvocationOperation>())
                .Where(call => call.TargetMethod.Arity == 1 && IsElementProperty(call, view)))
            {
                inferred.Add(new("inferred foreach prefix", (state, prefix) =>
                    Quantifier(predicate, WithEntryBindings(_entry, state), new Frame(_entry, true), prefix).Condition));
            }
        }

        return inferred;
    }
}
