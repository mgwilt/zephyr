using System;
using System.Collections.Generic;
using System.Reflection.Metadata;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private State? _guardInput;

    public string? VerifyGuard(CilImage image)
    {
        if (!_method.CheckedEntryPoint)
        {
            return null;
        }

        _paths = 0;
        _prover.Layer = "guard";
        CilBody body = image.ReadGuard(_method);
        var instructions = CilInstruction.Decode(body, _method);
        ExploreCil(InitialFrame(_guardInput!, body, guard: true), body, instructions, image, []);
        return Convert.ToHexStringLower(SHA256.HashData(body.Bytes.AsSpan()));
    }

    // An acyclic wrapper has just two exits. A rejection proves the negated
    // domain. A tail call proves the domain and the identity of every input.
    // Neither path may write caller storage before making that decision.
    private bool CheckGuardInstruction(CilInstruction instruction, FrameState frame, CilBody body,
        Dictionary<int, CilInstruction> instructions, CilImage image)
    {
        switch (instruction.Code)
        {
            case Ret:
                throw CilImage.InvalidGuard(_method, "A normal return bypasses the kernel.");
            case >= Stelem_i1 and <= Stelem_i8 or >= Stind_i1 and <= Stind_i8 or Localloc or Cpblk or Initblk:
                throw CilImage.InvalidGuard(_method, "A guard cannot store elements or allocate a buffer.");
            case Call:
                int token = (int)instruction.Operand;
                if (image.DirectCall(token) is { } target)
                {
                    if (ReferenceEquals(target, _method))
                    {
                        CheckForwarding(frame, instruction, body, instructions);
                        return true;
                    }

                    if (!target.IsModel)
                    {
                        throw CilImage.InvalidGuard(_method, "Only models may be called before the kernel.");
                    }
                }

                if (image.ResolveSpan(token) is { Name: "Fill" or "Clear" or "CopyTo" or "TryCopyTo" } ||
                    image.ResolveBinaryPrimitive(token) is { Writes: true })
                {
                    throw CilImage.InvalidGuard(_method, "A guard cannot write through a span.");
                }

                break;
        }

        return false;
    }

    private void CheckGuardRejection(State state, ExceptionCall call, int offset)
    {
        if (call is not { Type: "System.ArgumentException", Arity: 1, First: not null })
        {
            throw CilImage.InvalidGuard(_method, "Expected an ArgumentException with a constant message.");
        }

        _prover.Prove(state, Z.MkNot(_entry.Path), "ZPH4003",
            $"The checked entry point can reject a valid call at IL_{offset:x4}.",
            _method.Location, DiagnosticHelp.Explain("ZPH4003"));
    }

    private void CheckForwarding(FrameState frame, CilInstruction call, CilBody body,
        Dictionary<int, CilInstruction> instructions)
    {
        var parameters = _method.Symbol.Parameters;
        if (frame.Stack.Count != parameters.Length || !ForwardsResult(call, body, instructions))
        {
            throw CilImage.InvalidGuard(_method, "The wrapper must return the kernel result directly.");
        }

        _prover.Prove(frame.State, _entry.Path, "ZPH4003",
            $"The checked entry point can admit an invalid call at IL_{call.Offset:x4}.",
            _method.Location, DiagnosticHelp.Explain("ZPH4003"));

        foreach (IParameterSymbol parameter in parameters)
        {
            Value original = _entry.Bindings[parameter];
            CilType type = CilImage.ParameterType(parameter.Type)!.Value;
            CilSlot actual = frame.Stack[parameter.Ordinal];
            BoolExpr same;
            if (original.Buffer is { } buffer)
            {
                BufferView view = RequireReference(actual, type, frame.State).View!;
                same = buffer.IsArray ? SameArray(buffer, view) : SameView(buffer, view);
            }
            else if (type.IsTuple)
            {
                same = EqualValues(original, new Value(Tuple: RequireTuple(actual, type)));
            }
            else if (actual.Bits is { } bits && bits.SortSize == StackWidth(type.Element))
            {
                same = Z.MkEq(PushValue(original), bits);
            }
            else
            {
                throw CilImage.InvalidGuard(_method, $"Unexpected argument type for '{parameter.Name}'.");
            }

            _prover.Prove(frame.State, same, "ZPH4003",
                $"The checked entry point can change '{parameter.Name}' at IL_{call.Offset:x4}.",
                _method.Location, DiagnosticHelp.Explain("ZPH4003"), parameter.Locations[0]);
        }
    }

    // Release emits call/ret. Debug may round-trip the result through
    // an exactly typed local and jump to the shared return statement.
    // There is no handler, branch on the result or second invocation.
    private bool ForwardsResult(CilInstruction call, CilBody body, Dictionary<int, CilInstruction> instructions)
    {
        bool returnsValue = !_method.Symbol.ReturnsVoid;
        if (returnsValue && body.MaxStack == 0)
        {
            return false;
        }

        int? stored = null;
        bool loaded = false;
        int offset = call.Next;
        while (instructions.TryGetValue(offset, out CilInstruction current))
        {
            offset = current.Next;
            switch (current.Code)
            {
                case Nop:
                    break;
                case Br:
                    // Decode rejected all back edges.
                    offset = (int)current.Operand;
                    break;
                case >= Stloc_0 and <= Stloc_3 or Stloc_s or Stloc when returnsValue && stored == null:
                    int index = current.Code is >= Stloc_0 and <= Stloc_3
                        ? current.Code - Stloc_0 : (int)current.Operand;
                    if ((uint)index >= body.Locals.Length || body.Locals[index] != CilImage.ParameterType(_method.Symbol.ReturnType))
                    {
                        return false;
                    }

                    stored = index;
                    break;
                case >= Ldloc_0 and <= Ldloc_3 or Ldloc_s or Ldloc when stored != null && !loaded:
                    int source = current.Code is >= Ldloc_0 and <= Ldloc_3
                        ? current.Code - Ldloc_0 : (int)current.Operand;
                    if (stored != source)
                    {
                        return false;
                    }

                    loaded = true;
                    break;
                case Ret:
                    return stored == null || loaded;
                default:
                    return false;
            }
        }

        return false;
    }
}
