using System.Reflection.Metadata;
using Zephyr.Native.Arm64;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    private void BinaryPrimitiveCall(BinaryPrimitive primitive)
    {
        int width = 8 * primitive.Size;
        bool wide = width == 64;
        if (primitive.Operation == BinaryOperation.Reverse)
        {
            int source = PopSlot(out _);
            int result = Push(wide);
            if (width > 8)
            {
                _code.Reverse(width, result, source);
            }

            Narrow(result, primitive.Type);
            return;
        }

        int data = -1;
        if (primitive.Writes)
        {
            data = PopSlot(out _);
        }
        else if (primitive.Operation == BinaryOperation.TryRead)
        {
            StackSlot address = Take();
            if (address.Kind != CilKind.OutAddress || _locals[address.LocalAddress] != new CilType(primitive.Type))
            {
                throw Unsupported("TryRead requires a matching integer out local.");
            }

            data = _localRegisters[address.LocalAddress];
            _code.Constant(wide, data, 0);
        }

        StackSlot span = Take();
        if (span.Parameter < 0 || span.Table != null || span.Element ||
            span.Kind != (primitive.Writes ? CilKind.Span : CilKind.ReadOnlySpan) ||
            _parameters[span.Parameter].Element != SignatureTypeCode.Byte)
        {
            throw Unsupported("Expected a byte span bound to an input parameter.");
        }

        int pointer = _registers[span.Parameter];
        int index = span.Descriptor ? NextSlot : Zero;
        int skip = -1;
        if (primitive.Conditional)
        {
            skip = _emission.NextLabel++;
            _code.Constant(false, Scratch, (ulong)primitive.Size);
            _code.Compare(false, span.Descriptor ? NextSlot + 1 : pointer + 1, Scratch);
            _code.Branch(skip, Condition.Below);
        }

        if (primitive.Writes)
        {
            if (primitive.BigEndian)
            {
                _code.Reverse(width, data, data);
            }

            _code.Access(true, width, false, data, pointer, index, byteIndex: true);
        }
        else
        {
            if (primitive.Operation == BinaryOperation.Read)
            {
                data = Push(wide);
            }

            _code.Access(false, width, false, data, pointer, index, byteIndex: true);
            if (primitive.BigEndian)
            {
                _code.Reverse(width, data, data);
            }

            Narrow(data, primitive.Type);
        }

        if (primitive.Conditional)
        {
            // The load, store, extension and byte reversal all preserve
            // condition flags. Keep the descriptor live until after access.
            _code.Label(skip);
            _code.Set(Push(false), Condition.AboveOrEqual);
        }
    }
}
