using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using Zephyr.Native.Arm64;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    private sealed record RegisterBuffer(CilType Type, int First, int Count)
    {
        public int Stride => NativeTupleLayout.FieldSize(Type.Element);
        public int Width => 8 * Stride;
        public int PerWord => 8 / Stride;
        public int Words => BufferLayout.WordCount(Count * Stride);
    }

    private readonly RegisterBuffer?[] _buffers;
    private readonly Dictionary<int, RegisterBuffer> _localBuffers = [];

    // Reserve stable slots before assigning evaluation stack temporaries. CIL
    // validation already ties localloc to a single Span<T> constructor, proves
    // the allocation size and checks every initializer address. Require a
    // literal element count on the only incoming edge to the constructor.
    private int AllocateBuffers(Dictionary<int, CilInstruction>.ValueCollection instructions, int first)
    {
        if (!instructions.Any(i => i.Code == Localloc))
        {
            return first;
        }

        HashSet<int> targets = instructions.SelectMany(i => i.Targets ?? []).ToHashSet();
        int pending = -1;
        CilInstruction previous = default;
        int next = first;
        foreach (CilInstruction instruction in instructions.OrderBy(i => i.Offset))
        {
            if (instruction.Code == Localloc)
            {
                if (pending >= 0)
                {
                    throw Unsupported("Expected one local allocation at a time.");
                }

                pending = instruction.Offset;
            }
            else if (instruction.Code == Newobj && _image.ResolveSpan((int)instruction.Operand) is
            { Name: ".ctor", Count: 2, Owner.Kind: CilKind.Span } span)
            {
                int count = previous.Code switch
                {
                    >= Ldc_i4_0 and <= Ldc_i4_8 => previous.Code - Ldc_i4_0,
                    Ldc_i4_s or Ldc_i4 => (int)previous.Operand,
                    _ => -1
                };
                if (pending < 0 || targets.Contains(instruction.Offset) || count <= 0)
                {
                    throw Unsupported("A native stackalloc span needs a fixed positive element count.");
                }

                var buffer = new RegisterBuffer(span.Owner, next, count);
                if (count > (Assembler.FixedRegisters - (next - first)) * buffer.PerWord ||
                    buffer.Words > Scratch - next)
                {
                    throw Unsupported("Native stackalloc spans require at most 17 packed words in total.");
                }

                _localBuffers.Add(pending, buffer);
                next += buffer.Words;
                pending = -1;
            }

            previous = instruction;
        }

        if (pending != -1)
        {
            throw Unsupported("Expected a typed span over a fixed local allocation.");
        }

        return next;
    }

    private void StartBuffer(int offset)
    {
        PopSlot(out _);
        RegisterBuffer buffer = _localBuffers[offset];
        // Give predicated stores a defined fallback. Uninitialized cells
        // remain unreadable in both source and CIL verification.
        for (int i = 0; i < buffer.Words; i++)
        {
            _code.Constant(true, buffer.First + i, 0);
        }

        // A pending pointer is just a byte offset into this allocation.
        int index = Push(new StackSlot(false, Kind: CilKind.LocalPointer, Buffer: buffer));
        _code.Constant(false, index, 0);
    }

    private RegisterBuffer PopBuffer() =>
        Take() is { Kind: CilKind.LocalPointer, Buffer: { } buffer } ? buffer :
            throw Unsupported("Expected a reference into the pending stack allocation.");

    private void CreateBufferSpan(CilType type)
    {
        PopSlot(out _);
        RegisterBuffer buffer = PopBuffer();
        if (buffer.Type != type)
        {
            throw Unsupported("The local span constructor must match its allocation.");
        }

        _initializerSpans.Clear();
        Push(new StackSlot(false, Kind: type.Kind, Buffer: buffer));
    }

    private void InitializeBuffer(ILOpCode op)
    {
        PopSlot(out _);
        if (op == Initblk)
        {
            int value = PopSlot(out _);
            RegisterBuffer block = PopBuffer();
            _code.Extend(false, value, value, 8, signed: false);
            _code.Constant(true, Scratch, 0x0101010101010101UL);
            _code.Multiply(true, value, value, Scratch);
            for (int i = 0; i < block.Words; i++)
            {
                _code.Move(true, block.First + i, value);
            }

            return;
        }

        StackSlot source = Take();
        CilData data = source switch
        {
            { Kind: CilKind.DataAddress } => _image.ReadData(source.DataToken, _method),
            { Element: true, Table: { } table } => table.Data,
            _ => throw Unsupported("Expected embedded initializer data for a local buffer.")
        };
        RegisterBuffer buffer = PopBuffer();
        if (data.Bytes.Length != buffer.Stride * buffer.Count)
        {
            throw Unsupported("The initializer must cover the complete local buffer.");
        }

        for (int i = 0; i < buffer.Words; i++)
        {
            int offset = i * 8;
            ulong bits = TableEncoding.Pack(data.Bytes.AsSpan(offset, Math.Min(8, data.Bytes.Length - offset)));
            _code.Constant(true, buffer.First + i, bits);
        }
    }

    private void StoreBufferInitializer(ILOpCode op)
    {
        int data = PopSlot(out _);
        RegisterBuffer buffer = PopBuffer();
        int width = op switch
        {
            Stind_i1 => 8,
            Stind_i2 => 16,
            Stind_i4 => 32,
            Stind_i8 => 64,
            _ => throw Unsupported("Expected an integral buffer initializer.")
        };
        if (width != buffer.Width)
        {
            throw Unsupported("A local initializer must match the element width.");
        }

        StoreBuffer(buffer, data, NextSlot, data + 1, byteIndex: true);
    }

    // Dynamic loads select the word containing the index. A 64-bit
    // variable shift consumes only the low six bits of the bit offset.
    private void LoadBuffer(RegisterBuffer buffer, int index, int result, int packed, bool signed)
    {
        if (packed >= Scratch)
        {
            throw Unsupported("A packed buffer load requires a free temporary.");
        }

        _code.Move(true, packed, buffer.First);
        for (int i = 1; i < buffer.Words; i++)
        {
            _code.Constant(false, Scratch, (uint)(i * buffer.PerWord));
            _code.Compare(false, index, Scratch);
            _code.Select(true, packed, buffer.First + i, packed, Condition.AboveOrEqual);
        }

        ExtractElement(buffer.Width, signed, index, result, packed, wide: true, single: buffer.Count == 1);
    }

    // Track a byte or element offset as a bit position. Its high bits
    // choose a word and the low six place the mask within that word.
    // CIL validation proves alignment and the complete access range.
    private void StoreBuffer(RegisterBuffer buffer, int data, int index, int temporary, bool byteIndex = false)
    {
        int bit = temporary;
        int mask = temporary + 1;
        int field = temporary + 2;
        int updated = temporary + 3;
        if (updated >= Scratch)
        {
            throw Unsupported("A packed buffer store requires four free temporaries.");
        }

        _code.Constant(false, Scratch, BufferLayout.ShiftScale(byteIndex ? 8 : buffer.Width));
        _code.ShiftLeft(false, bit, index, Scratch);
        if (buffer.Width < 64)
        {
            _code.Constant(true, mask, (1UL << buffer.Width) - 1);
            _code.And(true, field, data, mask);
            _code.ShiftLeft(true, field, field, bit);
            _code.ShiftLeft(true, mask, mask, bit);
            _code.Not(true, mask, mask);
        }
        else
        {
            field = data;
        }

        if (buffer.Words > 1)
        {
            _code.Constant(false, Scratch, 6);
            _code.ShiftRight(false, bit, bit, Scratch, signed: false);
        }

        for (int i = 0; i < buffer.Words; i++)
        {
            int word = buffer.First + i;
            if (buffer.Width < 64)
            {
                _code.And(true, updated, word, mask);
                _code.Or(true, updated, updated, field);
            }
            else
            {
                updated = field;
            }

            if (buffer.Words == 1)
            {
                _code.Move(true, word, updated);
            }
            else
            {
                _code.Constant(false, Scratch, (uint)i);
                _code.Compare(false, bit, Scratch);
                _code.Select(true, word, updated, word, Condition.Equal);
            }
        }
    }

    private void LoadFixed(RegisterBuffer buffer, int index, int data, bool signed = false)
    {
        var (relative, shift, _) = BufferLayout.Field(index, buffer.Width);
        int word = buffer.First + relative;
        if (shift != 0)
        {
            _code.Constant(false, Scratch, (uint)shift);
            _code.ShiftRight(true, data, word, Scratch, signed: false);
            word = data;
        }

        if (buffer.Width < 32)
        {
            _code.Extend(false, data, word, buffer.Width, signed);
        }
        else
        {
            _code.Move(buffer.Width == 64, data, word);
        }
    }

    private void StoreFixed(RegisterBuffer buffer, int index, int data, int temporary, NativeSpan? window = null)
    {
        var (relative, shift, mask) = BufferLayout.Field(index, buffer.Width);
        int word = buffer.First + relative;
        int updated = data;
        if (buffer.Width < 64)
        {
            updated = temporary;
            _code.Constant(true, Scratch, mask >> shift);
            _code.And(true, updated, data, Scratch);
            if (shift != 0)
            {
                _code.Constant(false, Scratch, (uint)shift);
                _code.ShiftLeft(true, updated, updated, Scratch);
            }

            _code.Constant(true, Scratch, ~mask);
            _code.And(true, Scratch, word, Scratch);
            _code.Or(true, updated, updated, Scratch);
        }

        if (window is { Offset: not Zero } span)
        {
            _code.Constant(false, Scratch, (uint)index);
            _code.Subtract(false, Scratch, Scratch, span.Offset);
            _code.Compare(false, Scratch, span.Length);
            _code.Select(true, word, updated, word, Condition.Below);
        }
        else
        {
            _code.Move(true, word, updated);
        }
    }
}
