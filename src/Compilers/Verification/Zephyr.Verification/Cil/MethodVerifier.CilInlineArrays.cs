using System;
using System.Collections.Generic;
using System.Linq;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private readonly Dictionary<int, int> _singletonSpans = [];

    // A one-element span can be backed by the address of a single scalar.
    // Treat it as private storage only for a dedicated temporary with one
    // store, one address use and no other instructions naming that slot.
    private void CheckInlineStorage(CilBody body, Dictionary<int, CilInstruction> instructions)
    {
        if (!body.Locals.Any(type => type.Kind == CilKind.InlineArray) &&
            !instructions.Values.Any(i => i.Code == Newobj))
        {
            return;
        }

        var loops = instructions.Values.Where(i => _sourceLoops.Count != 0 && i.Targets is [int start] && start <= i.Offset)
            .Select(i => (Start: i.Targets![0], End: i.Offset)).ToArray();
        var targets = instructions.Values.SelectMany(i => i.Targets ?? []).ToHashSet();
        foreach (var group in instructions.Values.Where(i => (uint)i.LocalSlot < body.Locals.Length).GroupBy(i => i.LocalSlot))
        {
            CilType type = body.Locals[group.Key];
            if (type.Kind == CilKind.InlineArray)
            {
                // The loop mapping carries named span descriptors and their
                // storage. An unmapped backing local cannot be reused across
                // a loop cut or reinitialized inside the loop.
                if (loops.Any(loop => group.Min(i => i.Offset) <= loop.End && group.Max(i => i.Offset) >= loop.Start))
                {
                    throw CilImage.Unsupported(_method, "Keep the inline array initializer outside the loop.");
                }

                continue;
            }

            if (type.IsScalar && group.Count() == 2 &&
                group.OrderBy(i => i.Offset).ToArray() is
                [{ Code: >= Stloc_0 and <= Stloc_3 or Stloc or Stloc_s } store, { Code: Ldloca or Ldloca_s } address] &&
                store.Next == address.Offset && !targets.Contains(address.Offset) && !targets.Contains(address.Next) &&
                instructions.TryGetValue(address.Next, out var next) && next.Code == Newobj &&
                !loops.Any(loop => next.Offset >= loop.Start && next.Offset <= loop.End))
            {
                _singletonSpans.Add(next.Offset, group.Key);
            }
        }
    }

    private void CreateSingletonSpan(FrameState frame, CilType type, CilSlot address, int offset)
    {
        if (frame.Guard || !_singletonSpans.TryGetValue(offset, out int slot) || address.LocalAddress != slot ||
            address.Type != (type with { Kind = CilKind.OutAddress }) || frame.Locals[slot].Bits is not { } bits)
        {
            throw CilImage.Unsupported(_method, "Expected a dedicated temporary for a one-element span.");
        }

        BufferView view = StackBuffer(frame.State, CilWord(type.Element), Z.MkBV(1, 32), _method.Location);
        Write(frame.State, view, Z.MkBV(0, 32), FromStack(bits, type.Element), _method.Location);
        frame.Stack.Add(new CilSlot(null, type, view));
    }

    private void InitializeInlineArray(FrameState frame, int slot, CilType type)
    {
        // Reinitialization must clear the same cells. A view already
        // derived from this slot continues to observe subsequent writes.
        BufferView view = frame.Locals[slot].View ??
            StackBuffer(frame.State, CilWord(type.Element), Z.MkBV(type.InlineLength, 32), _method.Location);
        Fill(frame.State, view, Z.MkBV(0, view.Element.Width), _method.Location);
        frame.Locals[slot] = new CilSlot(null, type, view);
    }

    private void ExecuteInlineCall(InlineArrayMember member, FrameState frame, Value indexOrLength, CilSlot address)
    {
        if (address.Type != member.Buffer.Address || address.LocalAddress is not int slot ||
            frame.Locals[slot].View is not { } view)
        {
            throw CilImage.Unsupported(_method, "Expected initialized inline storage of the exact buffer and element types.");
        }

        if (member.Result.Kind == CilKind.ElementAddress)
        {
            CheckIndex(frame.State, view, indexOrLength, _method.Location);
            frame.Stack.Add(new CilSlot(null, member.Result, view, indexOrLength.Bits));
        }
        else
        {
            Value span = Slice(view, [_numbers.Constant(0, Word.Int32), indexOrLength], frame.State, _method.Location);
            frame.Stack.Add(TypedSlot(span, member.Result));
        }
    }
}
