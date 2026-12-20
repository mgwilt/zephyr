using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using Microsoft.Z3;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // Admit only a terminal sequence of constant loads, newobj and throw.
    // Do not introduce arbitrary object references into the symbolic stack.
    // Every path, including any branch into the sequence, must match this
    // shape independently and supply the complete set of arguments.
    private bool TryExecuteThrow(CilInstruction first, FrameState frame, int maxStack,
        Dictionary<int, CilInstruction> instructions, CilImage image)
    {
        if (frame.Stack.Count != 0 || frame.PendingBlock != null)
        {
            return false;
        }

        CilInstruction current = first;
        string? firstArgument = null;
        string? secondArgument = null;
        int count = 0;
        while (current.Code is ILOpCode.Ldstr or ILOpCode.Ldnull)
        {
            if (++count > 2)
            {
                return false;
            }

            string? value = current.Code == ILOpCode.Ldstr ? image.ReadLiteral((int)current.Operand) : null;
            if (count == 1)
            {
                firstArgument = value;
            }
            else
            {
                secondArgument = value;
            }

            if (!instructions.TryGetValue(current.Next, out current))
            {
                return false;
            }
        }

        if (current.Code != ILOpCode.Newobj ||
            !instructions.TryGetValue(current.Next, out var terminal) || terminal.Code != ILOpCode.Throw ||
            image.ResolveExceptionConstructor((int)current.Operand) is not { } constructor ||
            constructor.Arity != count || maxStack < 1 || count > maxStack)
        {
            return false;
        }

        var call = new ExceptionCall(constructor.Type, count, firstArgument, secondArgument);
        State state = frame.State;
        if (frame.Guard)
        {
            CheckGuardRejection(state, call, terminal.Offset);
            return true;
        }

        var cases = _exceptions.Where(e => MethodContract.IsFrameworkType(e.Type) &&
            e.Type.ToDisplayString() == call.Type).ToArray();
        _prover.Prove(state, Z.MkOr(cases.Select(e => e.Condition).ToArray()), "ZPH2012",
            $"CIL at IL_{terminal.Offset:x4} can throw '{call.Type}' outside its declared case.", _method.Location,
            "Check the exception type and branch condition.", cases.FirstOrDefault().Clause?.Location);
        if (cases.Length > 0)
        {
            CheckExceptionalPostconditions(cases[0].Type, state, _method.Location);
        }

        var exits = _sourceThrows.Where(t => t.State.Origin == state.Origin && t.Call == call).ToArray();
        BoolExpr matches = Z.MkOr(exits.Select(t =>
            Z.MkAnd(t.State.Path, SameMemory(state, t.State))).ToArray());
        _prover.Prove(state, matches, "ZPH4002",
            $"CIL at IL_{terminal.Offset:x4} can differ from the source exception or memory.", _method.Location,
            "Preserve the constructor arguments and all writes before throwing.", exits.FirstOrDefault().Location);
        _prover.ClearMemoryComparisons();
        return true;
    }
}
