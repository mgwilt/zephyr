using System;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection.Metadata;
using Microsoft.Z3;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    // Model the narrow pattern emitted by C# for stackalloc. A local pointer
    // has an offset into exactly one pending block. It cannot be read as an
    // integer, escape, or become a span of another allocation.
    private sealed record Initializer(BitVecExpr Offset, uint Width, BitVecExpr Bits);
    private sealed record LocalBlock(BitVecExpr Bytes, ImmutableArray<Initializer> Stores,
        BitVecExpr? RepeatedByte = null, CilData? Data = null);

    private CilSlot LocalOffset(FrameState frame, ILOpCode op, CilSlot left, CilSlot right)
    {
        if ((right.Type.Kind == CilKind.LocalOffset ? right.Index : right.Bits) is not { SortSize: 32 } value)
        {
            throw CilImage.Unsupported(_method, "Expected a 32-bit local block offset or element width.");
        }

        // Require the same result on both 32-bit and 64-bit hosts.
        BitVecExpr a = Z.MkZeroExt(32, left.Index!);
        BitVecExpr b = Z.MkZeroExt(32, value);
        BitVecExpr size = (op, left.Type.Kind) switch
        {
            (Mul_ovf_un, CilKind.AllocationSize) => Z.MkBVMul(a, b),
            (Mul, CilKind.LocalOffset) => Z.MkBVMul(a, b),
            (Add, CilKind.LocalPointer) when frame.PendingBlock != null => Z.MkBVAdd(a, b),
            _ => throw CilImage.Unsupported(_method, "Unsupported operation on local stack storage.")
        };
        _prover.Prove(frame.State, Z.MkBVULE(size, Z.MkBV(int.MaxValue, 64)), "ZPH2005",
            "A local block size or offset may exceed the supported address range.", _method.Location);
        return left with { Index = Z.MkExtract(31, 0, size) };
    }

    private void StoreInitializer(FrameState frame, CilSlot pointer, ILOpCode op, BitVecExpr bits)
    {
        uint width = op switch
        {
            Stind_i1 => 8,
            Stind_i2 => 16,
            Stind_i4 => 32,
            Stind_i8 => 64,
            _ => throw CilImage.Unsupported(_method, "Expected an integral initializer.")
        };
        if (frame.PendingBlock is not { } block || bits.SortSize != Math.Max(32, width))
        {
            throw CilImage.Unsupported(_method, "Invalid stack initializer store.");
        }

        var store = new Initializer(pointer.Index!, width, _numbers.Resize(bits, false, width));
        frame.PendingBlock = block with { Stores = block.Stores.Add(store) };
    }

    private void InitializeBlock(FrameState frame, ILOpCode op, int alignment, Func<CilSlot> pop)
    {
        CilSlot count = pop();
        CilSlot source = pop();
        if (count.Bits is not { SortSize: 32 } size ||
            pop() is not { Type.Kind: CilKind.LocalPointer, Index: { } offset } ||
            frame.PendingBlock is not { RepeatedByte: null, Data: null, Stores.IsEmpty: true } block)
        {
            throw CilImage.Unsupported(_method, "Expected an initial whole-block write.");
        }

        _prover.Prove(frame.State, Z.MkAnd(Z.MkEq(offset, Z.MkBV(0, 32)), Z.MkEq(block.Bytes, size)),
            "ZPH4002", "A bulk initializer must match the local allocation.", _method.Location);
        if (op == Initblk && source.Bits is { SortSize: 32 } bits)
        {
            frame.PendingBlock = block with { RepeatedByte = Z.MkExtract(7, 0, bits) };
        }
        else if (op == Cpblk && source is { Type.Kind: CilKind.DataAddress, StaticData: { } data } &&
            data.Address % (alignment == 0 ? 8 : alignment) == 0)
        {
            _prover.Prove(frame.State, Z.MkEq(size, Z.MkBV(data.Bytes.Length, 32)), "ZPH4002",
                "The copy must cover exactly the embedded data.", _method.Location);
            frame.PendingBlock = block with { Data = data };
        }
        else
        {
            throw CilImage.Unsupported(_method, "Invalid initializer alignment or source.");
        }
    }

    private void InitializeArray(FrameState frame, Func<CilSlot> pop)
    {
        if (pop() is not { Type.Kind: CilKind.DataHandle, StaticData: { } data } ||
            pop() is not { Type.Kind: CilKind.Array, View: { IsArray: true } view } ||
            !frame.State.Allocations.Contains(view))
        {
            throw CilImage.Unsupported(_method, "Expected a fresh local array and a compiler data field handle.");
        }

        WriteInitializerData(frame.State, view, data);
    }

    private void WriteInitializerData(State state, BufferView view, CilData data)
    {
        Word element = view.Element;
        int bytes = (int)element.Width / 8;
        if (bytes is not (1 or 2 or 4 or 8) || data.Bytes.Length % bytes != 0)
        {
            throw CilImage.Unsupported(_method, "Expected complete initializer elements.");
        }

        _prover.Prove(state, Z.MkEq(view.Length, Z.MkBV(data.Bytes.Length / bytes, 32)), "ZPH4002",
            "The initializer data must match the number of destination elements.", _method.Location);
        for (int start = 0; start < data.Bytes.Length; start += bytes)
        {
            _cancellation.ThrowIfCancellationRequested();
            ulong bits = OperandReader.ReadElement(data.Bytes.AsSpan(start, bytes));
            Write(state, view, Z.MkBV(start / bytes, 32),
                Value.Number(Z.MkBV(bits, element.Width), element), _method.Location);
        }
    }

    private CilSlot LiteralSpan(State state, CilType type, CilData data, BitVecExpr length)
    {
        BufferView view = StackBuffer(state, CilWord(type.Element), length, _method.Location);
        State initializer = LiteralState(state, view.Element);
        WriteInitializerData(initializer, view, data);
        return new CilSlot(null, type, SealLiteral(state, view, initializer));
    }

    private void CreateStackSpan(FrameState frame, CilType type, Func<CilSlot> pop)
    {
        if (pop().Bits is not { SortSize: 32 } length ||
            pop() is not { Type.Kind: CilKind.LocalPointer, Index: { } offset } ||
            frame.PendingBlock is not { } block || frame.Stack.Any(s => s.Type.Kind == CilKind.LocalPointer))
        {
            throw CilImage.Unsupported(_method, "The constructor must consume the pending local pointer and element count.");
        }

        Word element = CilWord(type.Element);
        State state = frame.State;
        BufferView view = StackBuffer(state, element, length, _method.Location);
        BitVecExpr stride = Z.MkBV(element.Width / 8, 32);
        _prover.Prove(state, Z.MkAnd(Z.MkEq(offset, Z.MkBV(0, 32)),
            Z.MkEq(block.Bytes, Z.MkBVMul(length, stride))), "ZPH4002",
            "The stack storage does not match its typed span.", _method.Location);

        if (block.RepeatedByte is { } repeated)
        {
            Fill(state, view, Z.MkRepeat(element.Width / 8, repeated), _method.Location);
        }
        else if (block.Data is { } data)
        {
            WriteInitializerData(state, view, data);
        }

        foreach (Initializer store in block.Stores)
        {
            if (store.Width != element.Width)
            {
                throw CilImage.Unsupported(_method, "An initializer store differs from the span element width.");
            }

            BitVecExpr index = Z.MkBVUDiv(store.Offset, stride);
            _prover.Prove(state, Z.MkAnd(Z.MkBVULT(index, length), Z.MkEq(Z.MkBVMul(index, stride), store.Offset)),
                "ZPH2005", "An initializer can miss its stack allocation or be misaligned.", _method.Location);
            Write(state, view, index, Value.Number(store.Bits, element), _method.Location);
        }

        frame.PendingBlock = null;
        frame.Stack.Add(new CilSlot(null, type, view));
    }
}
