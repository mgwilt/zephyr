using System;
using System.Collections.Generic;
using Zephyr.Native.Arm64;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    private sealed record LiteralTable(CilType Type, CilData Data, int Count);

    private readonly Dictionary<(int Token, CilType Type, int Length), LiteralTable> _literalTables = [];

    private void PushInt32(int value)
    {
        // A byte table can occupy the full field or exclude a UTF-8
        // terminator. Keep the actual constructor argument for this use.
        int length = _stack.Count > 0 && _stack[^1].Kind == CilKind.DataAddress ? value : -1;
        _code.Constant(false, Push(new StackSlot(false, LiteralLength: length)), unchecked((uint)value));
    }

    // The CIL proof has checked the field, exact length and constructor.
    // Retain the field identity through locals and calls. No address of
    // compiler data survives into the relocatable native object.
    private void CreateTable(CilType type, bool pointer, bool assign)
    {
        int length = -1;
        if (pointer)
        {
            length = Take().LiteralLength;
            if (length < 0)
            {
                throw Unsupported("A byte table requires a constant element count.");
            }
        }

        StackSlot field = Take();
        if (field.Kind != (pointer ? CilKind.DataAddress : CilKind.DataHandle))
        {
            throw Unsupported("Expected a compiler data field for a read-only table.");
        }

        var key = (field.DataToken, type, length);
        if (!_literalTables.TryGetValue(key, out LiteralTable? table))
        {
            CilData data = _image.ReadData(field.DataToken, _method);
            if (pointer)
            {
                data = data.LiteralBytes(type, (uint)length);
                if (data.Bytes.Length != length)
                {
                    throw Unsupported("The byte table length does not match its compiler data.");
                }
            }

            int width = NativeTupleLayout.FieldSize(type.Element);
            if (data.Bytes.Length % width != 0)
            {
                throw Unsupported("Expected a table of complete elements.");
            }

            table = new LiteralTable(type, data, data.Bytes.Length / width);
            _literalTables.Add(key, table);
        }

        int local = assign ? Take().LocalAddress : -1;
        Push(new StackSlot(false, Kind: CilKind.ReadOnlySpan, Table: table));
        if (assign)
        {
            if (local < 0)
            {
                throw Unsupported("Expected a table destination local.");
            }

            SpanLocal(local, store: true, address: false);
        }
    }

    // Pack consecutive elements into 64-bit words. Select the last word
    // whose first element is at or before the requested index.
    private void SelectTableWord(LiteralTable table, int width, int index, int packed)
    {
        int stride = width / 8;
        if (table.Count == 0 || NativeTupleLayout.FieldSize(table.Type.Element) != stride || packed >= Scratch)
        {
            throw Unsupported("A literal table read needs a matching element width and one free register.");
        }

        ReadOnlySpan<byte> bytes = table.Data.Bytes.AsSpan();
        bool wide = bytes.Length > 4;
        for (int start = 0; start < bytes.Length;)
        {
            int count = Math.Min(8, bytes.Length - start);
            ulong bits = TableEncoding.Pack(bytes.Slice(start, count));
            if (start == 0)
            {
                _code.Constant(wide, packed, bits);
            }
            else
            {
                _code.Constant(false, Scratch, (uint)(start / stride));
                _code.Compare(false, index, Scratch);
                _code.Constant(true, Scratch, bits);
                _code.Select(true, packed, Scratch, packed, Condition.AboveOrEqual);
            }

            start += count;
        }
    }

    // The variable shift uses the low six bits of the bit offset. A
    // load-sized extension recovers the signed or unsigned CIL value.
    private void ExtractTableElement(LiteralTable table, int width, bool signed, int index, int result, int packed)
        => ExtractElement(width, signed, index, result, packed, table.Data.Bytes.Length > 4, table.Count == 1);

    private void ExtractElement(int width, bool signed, int index, int result, int packed, bool wide, bool single)
    {
        if (width == 64 || single)
        {
            _code.Move(wide, result, packed);
        }
        else
        {
            _code.Constant(false, Scratch, BufferLayout.ShiftScale(width));
            _code.ShiftLeft(false, result, index, Scratch);
            _code.ShiftRight(wide, result, packed, result, signed: false);
        }

        if (width < 32)
        {
            _code.Extend(false, result, result, width, signed);
        }
    }
}
