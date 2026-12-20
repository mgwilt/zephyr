using System;
using System.Reflection.Metadata;

namespace Zephyr.Verification;

/// <summary>
/// Natural C layout for a result containing only primitive integers on the
/// supported little-endian targets. Arguments use one slot per field.
/// </summary>
internal sealed class NativeTupleLayout
{
    private readonly int[] _offsets;

    public NativeTupleLayout(CilTupleShape fields)
    {
        int next = 0;
        int alignment = 1;
        _offsets = new int[fields.Count];
        for (int i = 0; i < fields.Count; i++)
        {
            int size = FieldSize(fields[i]);
            alignment = Math.Max(size, alignment);
            _offsets[i] = Align(next, size);
            next = _offsets[i] + size;
        }

        Size = Align(next, alignment);
    }

    public int Size { get; }

    public int Offset(int field) => _offsets[field];

    public static int ArgumentSlots(CilType type) => type.IsSpan ? 2 : type.IsTuple ? type.Fields.Count : 1;

    public static int FieldSize(SignatureTypeCode type) => type switch
    {
        SignatureTypeCode.Boolean or SignatureTypeCode.Byte or SignatureTypeCode.SByte => 1,
        SignatureTypeCode.Int16 or SignatureTypeCode.UInt16 or SignatureTypeCode.Char => 2,
        SignatureTypeCode.Int32 or SignatureTypeCode.UInt32 => 4,
        SignatureTypeCode.Int64 or SignatureTypeCode.UInt64 => 8,
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    private static int Align(int offset, int alignment) => (offset + alignment - 1) & -alignment;
}
