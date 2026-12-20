using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private readonly Stack<List<State>> _breaks = new();
    private readonly Stack<List<State>> _continues = new();

    private List<State> ExecuteSequence(IEnumerable<IOperation> operations, List<State> states)
    {
        foreach (IOperation statement in operations)
        {
            _cancellation.ThrowIfCancellationRequested();
            var following = new List<State>();
            foreach (State state in states)
            {
                following.AddRange(Execute(statement, state));
            }

            states = following;
        }

        return states;
    }

    private List<State> Execute(IOperation statement, State state)
    {
        Location location = statement.Syntax.GetLocation();
        switch (statement)
        {
            case IBlockOperation block:
                return ExecuteBlock(block, state);
            case IVariableDeclarationGroupOperation group:
                foreach (IVariableDeclarationOperation declaration in group.Declarations)
                {
                    foreach (IVariableDeclaratorOperation variable in declaration.Declarators)
                    {
                        if (variable.Symbol.RefKind != RefKind.None)
                        {
                            throw VerificationFailure.Unsupported(variable, "Ref locals are unsupported.");
                        }

                        if (variable.Initializer != null)
                        {
                            Value initial = Eval(variable.Initializer.Value, state);
                            CheckLoanEscape(initial, variable.Syntax.GetLocation());
                            state.Bindings[variable.Symbol] = initial;
                        }
                    }
                }

                break;
            case IExpressionStatementOperation expression:
                ExecuteExpression(expression.Operation, state);
                CheckUpdatedRefinements(expression.Operation, state);
                break;
            case IReturnOperation ret:
                Value? result = ret.ReturnedValue is null ? null : Eval(ret.ReturnedValue, state);
                CheckLoanEscape(result, location);
                CheckExit(state, result, location);
                return [];
            case IConditionalOperation conditional:
                CountPath(location);
                BoolExpr test = Eval(conditional.Condition, state).Condition;
                State other = state.Fork(Z.MkNot(test));
                List<State> exits = Execute(conditional.WhenTrue, state.Fork(test));
                exits.AddRange(conditional.WhenFalse == null ? [other] : Execute(conditional.WhenFalse, other));
                return exits;
            case IThrowOperation error:
                CheckThrow(error, state);
                return [];
            case ILoopOperation loop:
                return ExecuteLoop(loop, state);
            case IBranchOperation { BranchKind: BranchKind.Break } when _breaks.Count != 0:
                _breaks.Peek().Add(state);
                return [];
            case IBranchOperation { BranchKind: BranchKind.Continue } when _continues.Count != 0:
                _continues.Peek().Add(state);
                return [];
            case ISwitchOperation selection:
                return ExecuteSwitch(selection, state);
            case IEmptyOperation:
                break;
            default:
                throw VerificationFailure.Unsupported(statement);
        }

        return [state];
    }

    // Source, CIL, the public guard and each native decoder have
    // independent path budgets. Rechecking the same model in a new
    // layer must not consume the previous layer's expansion allowance.
    private void StartLayer(string layer)
    {
        _paths = 0;
        _expansions = 0;
        _prover.Layer = layer;
    }

    private void CountPath(Location location)
    {
        if (++_paths > _options.MaxPaths)
        {
            throw new VerificationFailure("ZPH1007", "The symbolic path budget was exhausted.", location,
                "Extract a helper with a contract or increase the path budget.");
        }
    }

    private List<State> ExecuteSwitch(ISwitchOperation selection, State state)
    {
        Value value = Eval(selection.Value, state);
        BoolExpr remaining = Z.MkTrue();
        var exits = new List<State>();
        _breaks.Push(exits);
        ISwitchCaseOperation? fallback = null;
        foreach (ISwitchCaseOperation section in selection.Cases)
        {
            // Each label has its own pattern variables and when clause.
            // Defer default until every other label has been tested, even
            // when it shares a body with an earlier case.
            foreach (ICaseClauseOperation clause in section.Clauses)
            {
                if (clause is IDefaultCaseClauseOperation)
                {
                    fallback = section;
                    continue;
                }

                State candidate = state.Fork();
                BoolExpr test = clause switch
                {
                    ISingleValueCaseClauseOperation single => MatchConstant(single.Value, value, candidate, null),
                    IPatternCaseClauseOperation pattern => EvalPattern(pattern.Pattern, value, candidate, null),
                    _ => throw VerificationFailure.Unsupported(clause)
                };

                CountPath(clause.Syntax.GetLocation());
                IOperation? guard = (clause as IPatternCaseClauseOperation)?.Guard;
                State branch = SelectArm(candidate, test, guard, null, ref remaining, out _);
                exits.AddRange(ExecuteSequence(section.Body, [branch]));
            }
        }

        State last = state.Fork(remaining);
        exits.AddRange(fallback == null ? [last] : ExecuteSequence(fallback.Body, [last]));
        _breaks.Pop();
        return exits;
    }

    private void ExecuteExpression(IOperation expression, State state)
    {
        Location location = expression.Syntax.GetLocation();
        switch (expression)
        {
            case IInvocationOperation call when MethodContract.IsMarker(call.TargetMethod) && call.TargetMethod.Name == "Prove":
                // CheckSpecificationPositions has validated the next call.
                break;
            case IInvocationOperation call when MethodContract.IsMarker(call.TargetMethod) && call.TargetMethod.Name == "Refine":
                CheckInitialRefinement(call, state);
                break;
            case IInvocationOperation call when MethodContract.IsMarker(call.TargetMethod) &&
                call.TargetMethod.Name is "Borrow" or "Move":
                ExecuteOwnership(call, state);
                break;
            case IInvocationOperation call when MethodContract.IsMarker(call.TargetMethod) && call.TargetMethod.Name == "Assert":
                BoolExpr fact = Eval(call.Arguments[0].Value, state, new Frame(_entry, true)).Condition;
                TrackGhosts(state, track: true);
                _prover.Prove(state, fact, "ZPH2008", "The assertion may fail.", location,
                    "Check the path conditions. Assertions are obligations, never unchecked assumptions.");
                TrackGhosts(state, track: false);
                Assume(state, fact);
                break;
            case IInvocationOperation call when MethodContract.IsMarker(call.TargetMethod) && call.TargetMethod.Name == "Ghost":
                ExecuteGhost(call, state);
                break;
            case IInvocationOperation call:
                Invoke(call, state, null);
                break;
            case IDeconstructionAssignmentOperation deconstruction:
                Deconstruct(deconstruction, state);
                break;
            case ISimpleAssignmentOperation { IsRef: false } assignment:
                if (assignment.Target is IDiscardOperation)
                {
                    Eval(assignment.Value, state);
                }
                else
                {
                    Assign(assignment.Target, state, _ => Eval(assignment.Value, state), readsTarget: false);
                }

                break;
            case ICompoundAssignmentOperation compound when compound.OperatorMethod == null && !compound.IsLifted &&
                compound.InConversion.IsIdentity && compound.OutConversion.IsIdentity:
                Assign(compound.Target, state, old => _numbers.Binary(state, compound.OperatorKind, old,
                    Eval(compound.Value, state), compound.IsChecked, location));
                break;
            case IIncrementOrDecrementOperation step when step.OperatorMethod == null && !step.IsLifted:
                Assign(step.Target, state, old => _numbers.Binary(state,
                    step.Kind == OperationKind.Increment ? BinaryOperatorKind.Add : BinaryOperatorKind.Subtract,
                    old, _numbers.Constant(1, old.Word), step.IsChecked, location));
                break;
            default:
                throw VerificationFailure.Unsupported(expression);
        }
    }

    private void Assign(IOperation target, State state, Func<Value, Value> expression, bool readsTarget = true)
    {
        if (target is IFieldReferenceOperation field)
        {
            AssignTupleField(field, state, expression);
            return;
        }

        ISymbol? symbol = ReferencedVariable(target);
        if (symbol != null)
        {
            state.Bindings.TryGetValue(symbol, out Value current);
            if (current.Buffer?.Borrower != null)
            {
                throw new VerificationFailure("ZPH2017", $"Cannot reassign borrowed local '{symbol.Name}'.",
                    target.Syntax.GetLocation(), DiagnosticHelp.Explain("ZPH2017"));
            }

            Value assigned = expression(current);
            CheckLoanEscape(assigned, target.Syntax.GetLocation());
            state.Moved = state.Moved.Remove(symbol);
            state.Bindings[symbol] = assigned;
            return;
        }

        (BufferView buffer, BitVecExpr index) = Element(target, state, null);
        Value existing = default;
        if (readsTarget)
        {
            RequireInitialized(state, buffer, target.Syntax.GetLocation(), index);
            existing = Value.Number(Read(state, buffer, index), buffer.Element);
        }

        Write(state, buffer, index, expression(existing), target.Syntax.GetLocation());
    }

    private static ISymbol? ReferencedVariable(IOperation operation) => operation switch
    {
        ILocalReferenceOperation local => local.Local,
        IParameterReferenceOperation parameter => parameter.Parameter,
        _ => null
    };

    private static IVariableDeclaratorOperation? PrecedingDeclaration(IInvocationOperation marker, ILocalSymbol local)
    {
        if (marker.Parent is IExpressionStatementOperation { Parent: IBlockOperation block } statement)
        {
            int index = block.Operations.IndexOf(statement);
            if (index > 0 && block.Operations[index - 1] is IVariableDeclarationGroupOperation
                {
                    Declarations: [{ Declarators: [{ Initializer: not null } variable] }]
                } && SymbolEqualityComparer.Default.Equals(variable.Symbol, local))
            {
                return variable;
            }
        }

        return null;
    }

}
