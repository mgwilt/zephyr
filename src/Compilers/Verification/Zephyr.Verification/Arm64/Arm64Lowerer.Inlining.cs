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
        // slots. Spans retain the original ABI pointer or literal table
        // across calls. The first consumed slot receives the return value.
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
            if (SpanType(span) != type)
            {
                throw Unsupported("Expected a compatible span argument to an inlined method.");
            }

            int pointer = span.Parameter >= 0 ? _registers[span.Parameter] : -1;
            arguments[i] = new ArgumentSlot(pointer, span.Descriptor ? NextSlot : -1, span.Table, span.Buffer);
        }

        int result = NextSlot;
        int continuation = _emission.NextLabel++;
        CilBody body = _image.Read(callee);
        Dictionary<int, CilInstruction> instructions = CilInstruction.Decode(body, callee, allowLoop: true);
        var nested = new Arm64Lowerer(callee, _image, body, _emission, instructions,
            result, continuation, _depth + 1, arguments, firstLocal);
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
