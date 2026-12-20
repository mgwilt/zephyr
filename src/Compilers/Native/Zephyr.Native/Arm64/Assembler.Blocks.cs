using System.Collections.Immutable;

namespace Zephyr.Native.Arm64;

internal sealed partial class Assembler
{
    // A copy takes two span descriptors. A fill takes a span and a count.
    // This selection already has physical registers and is never passed to
    // the scalar register allocator. Preserve the cursor at each guard.
    public static ImmutableArray<uint> WriteBytes(byte? fill, bool returnCount)
    {
        const int Body = 0, Small = 1, Tail = 2, Guard = 3;
        int cursor = fill.HasValue ? 3 : 4;
        int length = fill.HasValue ? 2 : 1;
        int destination = fill.HasValue ? 0 : 2;
        var code = new Assembler();
        code.Move(false, cursor, Zero);
        code.Branch(Guard);
        code.Label(Body);
        code.Subtract(false, 5, length, cursor);
        Transfer(64, Small);
        code.Label(Small);
        Transfer(16, Tail);
        code.Label(Tail);
        if (fill is byte value)
        {
            code.Constant(false, 5, value);
        }
        else
        {
            code.Access(false, 8, false, 5, 0, cursor);
        }

        code.Access(true, 8, false, 5, destination, cursor);
        Advance(1);
        code.Label(Guard);
        code.Compare(false, cursor, length);
        code.Branch(Body, Condition.Less);
        if (returnCount)
        {
            code.Move(false, 0, length);
        }

        code.Return();
        return code.ResolveBranches();

        void Advance(uint count) => code._words.Add(0x11000000u | count << 10 | Registers(cursor, cursor, 0));

        void Transfer(uint count, int smaller)
        {
            code._words.Add(0x71000000u | count << 10 | Registers(Zero, 5, 0));
            code.Branch(smaller, Condition.Below);
            if (fill is byte repeated)
            {
                // MOVI V0.16B, #imm8
                code._words.Add(0x4F00E400u | ((uint)repeated >> 5) << 16 | ((uint)repeated & 31) << 5);
            }

            for (int i = 0; i < count; i += 16)
            {
                if (!fill.HasValue)
                {
                    code._words.Add(0x3CE04800u | Registers(0, 0, cursor)); // LDR Q0, [X0, Wm, UXTW]
                }

                code._words.Add(0x3CA04800u | Registers(0, destination, cursor)); // STR Q0, [Xn, Wm, UXTW]
                Advance(16);
            }

            code.Branch(Guard);
        }
    }
}
