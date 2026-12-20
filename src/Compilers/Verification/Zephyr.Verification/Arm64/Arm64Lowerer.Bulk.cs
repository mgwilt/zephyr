using Zephyr.Native.Arm64;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    private readonly record struct NativeSpan(int Pointer, int Offset, int Length);

    // The descriptor lives on the CIL evaluation stack. Read both arguments
    // before reusing either slot for the TryCopyTo result.
    private void BulkSpanCall(SpanMember member)
    {
        int temporary = NextSlot;
        int width = NativeTupleLayout.FieldSize(member.Owner.Element) * 8;
        bool copy = member.Name is "CopyTo" or "TryCopyTo";
        bool conditional = member.Name == "TryCopyTo";
        int value = member.Name == "Fill" ? PopSlot(out _) : Zero;
        NativeSpan destination = PopSpan(CilKind.Span);
        NativeSpan source = copy ? PopSpan(member.Owner.Kind) : default;
        int count = copy ? source.Length : destination.Length;
        int failed = _emission.NextLabel++;
        int complete = _emission.NextLabel++;
        int done = _emission.NextLabel++;
        if (temporary + 3 >= Scratch)
        {
            throw Unsupported("Too few temporary slots for a span operation.");
        }

        if (conditional)
        {
            _code.Compare(false, count, destination.Length);
            _code.Branch(failed, Condition.Above);
        }

        // Empty spans need no dereference. Scratch holds the number of
        // remaining elements at the start of each iteration.
        _code.Move(false, Scratch, count);
        _code.Compare(false, Scratch, Zero);
        _code.Branch(complete, Condition.Equal);

        if (copy)
        {
            // Compare *effective* byte addresses, even when different slices
            // share the very same argument. Only the ordering uses pointers.
            // Actual loads and stores keep the original base and scale.
            int backward = _emission.NextLabel++;
            int from = Start(source, temporary);
            int to = Start(destination, temporary + 1);
            _code.Compare(true, to, from);
            _code.Branch(backward, Condition.Above);
            Transfer(descending: false);
            _code.Branch(complete);
            _code.Label(backward);
        }

        Transfer(descending: true);
        _code.Label(complete);
        if (conditional)
        {
            int result = Push(false);
            _code.Constant(false, result, 1);
            _code.Branch(done);
            _code.Label(failed);
            _code.Move(false, result, Zero);
            _code.Label(done);
        }

        NativeSpan PopSpan(CilKind kind)
        {
            StackSlot span = Take();
            if (span.Element || span.Parameter < 0 || span.Table != null || span.Kind != kind ||
                _parameters[span.Parameter].Element != member.Owner.Element)
            {
                throw Unsupported("Expected a span bound to an input parameter of the same element type.");
            }

            int pointer = _registers[span.Parameter];
            return span.Descriptor ? new(pointer, NextSlot, NextSlot + 1) : new(pointer, Zero, pointer + 1);
        }

        int Start(NativeSpan span, int target)
        {
            if (span.Offset == Zero)
            {
                return span.Pointer;
            }

            _code.Extend(true, target, span.Offset, 32, signed: false);
            for (int bits = 8; bits < width; bits *= 2)
            {
                _code.Add(true, target, target, target);
            }

            _code.Add(true, target, span.Pointer, target);
            return target;
        }

        void Transfer(bool descending)
        {
            int body = _emission.NextLabel++;
            int item = temporary;
            int index = temporary + 1;
            int data = temporary + 2;
            int one = temporary + 3;
            _code.Constant(false, one, 1);
            _code.Label(body);
            if (descending)
            {
                _code.Subtract(false, Scratch, Scratch, one);
                item = Scratch;
            }
            else
            {
                _code.Subtract(false, item, count, Scratch);
            }

            if (copy)
            {
                _code.Access(false, width, false, data, source.Pointer, Index(source));
            }

            _code.Access(true, width, false, copy ? data : value, destination.Pointer, Index(destination));
            if (!descending)
            {
                _code.Subtract(false, Scratch, Scratch, one);
            }

            _code.Compare(false, Scratch, Zero);
            _code.Branch(body, Condition.NotEqual);

            int Index(NativeSpan span)
            {
                if (span.Offset == Zero)
                {
                    return item;
                }

                _code.Add(false, index, span.Offset, item);
                return index;
            }
        }
    }
}
