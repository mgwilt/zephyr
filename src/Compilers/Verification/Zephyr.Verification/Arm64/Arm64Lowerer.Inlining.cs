using System.Collections.Generic;
using System.Linq;
using Zephyr.Native.Arm64;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    // All expansions share an instruction stream. Each has its own CIL offsets,
    // stack and local bindings but draws branch labels from the same sequence.
    private sealed class Emission(int maxExpansions)
    {
        public Assembler Code { get; } = new(extendedRegisters: true);
        public int Remaining { get; set; } = maxExpansions;
        public int NextLabel { get; set; }
    }

    private int Label(int offset)
    {
        if (!_labels.TryGetValue(offset, out int label))
        {
            _labels.Add(offset, label = _emission.NextLabel++);
        }

        return label;
    }

    private void InlineCall(MethodContract callee)
    {
        if (!callee.Total || !callee.NoAlloc || callee.IsModel && callee.Definition == null ||
            CilImage.ParameterType(callee.Symbol.ReturnType) is not ({ IsScalar: true } or { IsTuple: true }) ||
            callee.Symbol.Parameters.Any(p => CilImage.ParameterType(p.Type) is not
                ({ IsScalar: true } or { IsSpan: true } or { IsTuple: true })))
        {
            throw Unsupported($"Native calls require a Total, NoAlloc helper with scalar, tuple or void result. Cannot inline '{callee.Name}'.");
        }

        if (_depth >= 64 || _emission.Remaining-- <= 0)
        {
            throw Unsupported("Native call expansion exceeded the verification budget.");
        }

        // Keep scalar arguments and slice descriptors in their evaluation
        // slots. Every span still uses the original ABI pointer, even across
        // nested calls. The first consumed slot receives the return value.
        int firstLocal = NextSlot;
        var arguments = new ArgumentSlot[callee.Symbol.Parameters.Length];
        for (int i = arguments.Length - 1; i >= 0; i--)
        {
            CilType type = CilImage.ParameterType(callee.Symbol.Parameters[i].Type)!.Value;
            if (type.IsTuple)
            {
                arguments[i] = new ArgumentSlot(PopTuple(type.Fields));
                continue;
            }

            if (type.IsScalar)
            {
                arguments[i] = new ArgumentSlot(PopSlot(out _));
                continue;
            }

            StackSlot span = Take();
            if (!span.Element && span.Table is { } table && table.Type == type)
            {
                arguments[i] = new ArgumentSlot(-1, span.Descriptor ? NextSlot : -1, table);
                continue;
            }

            if (span.Element || span.Parameter < 0 || span.Table != null || span.Kind != type.Kind ||
                _parameters[span.Parameter].Element != type.Element)
            {
                throw Unsupported("Expected a compatible span argument to an inlined method.");
            }

            arguments[i] = new ArgumentSlot(_registers[span.Parameter], span.Descriptor ? NextSlot : -1);
        }

        int result = NextSlot;
        int continuation = _emission.NextLabel++;
        CilBody body = _image.Read(callee);
        Dictionary<int, CilInstruction> instructions = CilInstruction.Decode(body, callee, allowLoop: true);
        var nested = new Arm64Lowerer(callee, _image, body, _emission, result, continuation, _depth + 1,
            _image.UsesSlices(instructions.Values), arguments, firstLocal);
        nested.EmitBody(instructions);
        _code.Label(continuation);
        if (nested._result.IsTuple)
        {
            Push(new StackSlot(false, Kind: CilKind.Tuple, Tuple: nested._result.Fields));
        }
        else if (!callee.Symbol.ReturnsVoid)
        {
            Push(IsWide(CilImage.TypeCode(callee.Symbol.ReturnType)));
        }
    }
}
