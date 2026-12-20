using System.Collections.Generic;
using System.Collections.Immutable;

namespace Zephyr.Native.Arm64;

internal sealed partial class Assembler
{
    public static ImmutableArray<uint> SumWords(bool signed) => Reduce(signed, null);

    public static ImmutableArray<uint> CountBytes(byte marker) => Reduce(false, marker);

    // Keep the scalar search body and both original exits for short tails.
    // A full block returns a position 0..63, or 64 when no byte matched.
    public static ImmutableArray<uint> FindByte(ImmutableArray<uint> scalar)
    {
        const int Body = 0, Single = 1, Guard = 2, Advance = 3;
        var code = new Assembler();
        code._words.AddRange(scalar.AsSpan(0, 2));
        code.Branch(Guard);
        code.Label(Body);
        code.Subtract(false, 5, 1, 3);
        code._words.Add(0x710100BF); // cmp w5, #64
        code.Branch(Single, Condition.Below);
        code._words.Add(0x8B234006); // add x6, x0, w3, uxtw
        code._words.Add(0x4C4000C0); // ld4 {v0.16b, v1.16b, v2.16b, v3.16b}, [x6]
        code._words.Add(0x4E010C44); // dup v4.16b, w2
        code.CompareBytes();
        // Pack four consecutive match bits in each low nibble. Pair
        // adjacent nibbles to obtain a 64-bit mask in memory order.
        code._words.Add(0x6F095420); // sli v0.16b, v1.16b, #1
        code._words.Add(0x6F095462); // sli v2.16b, v3.16b, #1
        code._words.Add(0x6F0A5440); // sli v0.16b, v2.16b, #2
        code._words.Add(0x4F00E5E4); // movi v4.16b, #15
        code._words.Add(0x4E241C00); // and v0.16b, v0.16b, v4.16b
        code._words.Add(0x6F1C1400); // usra v0.8h, v0.8h, #4
        code._words.Add(0x0E212800); // xtn v0.8b, v0.8h
        code._words.Add(0x9E660005); // fmov x5, d0
        code._words.Add(0xDAC000A5); // rbit x5, x5
        code._words.Add(0xDAC010A5); // clz x5, x5
        code._words.Add(0x710100BF); // cmp w5, #64
        code.Branch(Advance, Condition.Equal);
        code.Add(false, 0, 3, 5);
        code.Return();
        code.Label(Advance);
        code._words.Add(0x11010063); // add w3, w3, #64
        code.Branch(Guard);
        code.Label(Single);
        code._words.AddRange(scalar.AsSpan(3, 6));
        code.Label(Guard);
        code.Compare(false, 3, 1);
        code.Branch(Body, Condition.Less);
        code._words.AddRange(scalar.AsSpan(11..));
        return code.ResolveBranches();
    }

    // x0/w1 is the input span, x2 (w2 for counts) is the running total,
    // and w3 is the loop cursor. The body handles 64 input bytes at once
    // or one scalar element. Both paths return to the same loop guard.
    private static ImmutableArray<uint> Reduce(bool signed, byte? marker)
    {
        const int Body = 0, Scalar = 1, Advance = 2, Guard = 3;
        uint elements = marker.HasValue ? 64u : 16u;
        var code = new Assembler();
        code.Move(false, 2, Zero);
        code.Move(false, 3, Zero);
        code.Branch(Guard);
        code.Label(Body);
        code.Subtract(false, 5, 1, 3);
        code._words.Add(0x71000000u | elements << 10 | Registers(Zero, 5, 0));
        code.Branch(Scalar, Condition.Below);

        code.LoadVectors(bytes: marker.HasValue);

        if (marker.HasValue)
        {
            code.CountLanes(marker.Value);
        }
        else
        {
            code.SumLanes(signed);
        }

        code.Add(!marker.HasValue, 2, 2, 5);
        code._words.Add(0x11000000u | elements << 10 | Registers(3, 3, 0));
        code.Branch(Guard);

        code.Label(Scalar);
        code.Access(false, marker.HasValue ? 8 : 32, false, 5, 0, 3);
        if (marker.HasValue)
        {
            code._words.Add(0x71000000u | (uint)marker.Value << 10 | Registers(Zero, 5, 0));
            code.Branch(Advance, Condition.NotEqual);
            code._words.Add(0x11000442); // add w2, w2, #1
        }
        else
        {
            if (signed)
            {
                code.Extend(true, 5, 5, 32, true);
            }

            code.Add(true, 2, 2, 5);
        }

        code.Label(Advance);
        code._words.Add(0x11000463); // add w3, w3, #1
        code.Label(Guard);
        code.Compare(false, 3, 1);
        code.Branch(Body, Condition.Less);
        code.Move(!marker.HasValue, 0, 2);
        code.Return();
        return code.ResolveBranches();
    }

    private void LoadVectors(bool bytes)
    {
        _words.Add(bytes ? 0x8B234006u : 0x8B234806u); // add x6, x0, w3, uxtw [#2]
        for (uint register = 0; register < 4; register++)
        {
            _words.Add(0x3DC000C0u | register << 10 | register); // ldr qN, [x6, #16*N]
        }
    }

    private void SumLanes(bool signed)
    {
        uint kind = signed ? 0 : 1u << 29;
        _words.Add(0x4EA02800 | kind); // [su]addlp v0.2d, v0.4s
        _words.Add(0x4EA02821 | kind); // [su]addlp v1.2d, v1.4s
        _words.Add(0x4EA06840 | kind); // [su]adalp v0.2d, v2.4s
        _words.Add(0x4EA06861 | kind); // [su]adalp v1.2d, v3.4s
        _words.Add(0x4EE18400); // add v0.2d, v0.2d, v1.2d
        _words.Add(0x5EF1B800); // addp d0, v0.2d
        _words.Add(0x9E660005); // fmov x5, d0
    }

    private void CompareBytes()
    {
        for (int i = 0; i < 4; i++)
        {
            _words.Add(0x6E248C00u | Registers(i, i, 0)); // cmeq vN.16b, vN.16b, v4.16b
        }
    }

    private void CountLanes(byte marker)
    {
        _words.Add(0x4F00E404u | ((uint)marker >> 5) << 16 | ((uint)marker & 31) << 5); // movi v4.16b
        CompareBytes();

        // Each comparison contributes -1 or zero modulo 256.
        _words.Add(0x4E218400); // add v0.16b, v0.16b, v1.16b
        _words.Add(0x4E238442); // add v2.16b, v2.16b, v3.16b
        _words.Add(0x4E228400); // add v0.16b, v0.16b, v2.16b
        _words.Add(0x4E31B800); // addv b0, v0.16b
        _words.Add(0x2E20B800); // neg v0.8b, v0.8b
        _words.Add(0x0E013C05); // umov w5, v0.b[0]
    }
}
