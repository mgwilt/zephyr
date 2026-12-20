using System;
using static Zephyr.Verification.X64Operation;

namespace Zephyr.Verification;

internal readonly partial record struct X64Instruction
{
    private ref partial struct Reader
    {
        private void Expect(scoped ReadOnlySpan<byte> bytes)
        {
            if (!_code[Position..].StartsWith(bytes))
            {
                throw Invalid(Position);
            }

            Position += bytes.Length;
        }

        // The only entry is MOV EAX,R11D. LEA RDX,[RDI+RAX*scale] consumes
        // the zero-extended index. The four unaligned loads read bytes 0..63.
        // Decode the entire sequence as one instruction for branch validation.
        private X64Instruction ReadReduction(int start)
        {
            byte address = Take();
            Expect([0xf3, 0x0f, 0x6f, 0x02, 0xf3, 0x0f, 0x6f, 0x4a, 0x10,
                0xf3, 0x0f, 0x6f, 0x52, 0x20, 0xf3, 0x0f, 0x6f, 0x5a, 0x30]);
            return address switch
            {
                0x87 => ReadSum(start),
                0x07 => ReadBytes(start),
                _ => throw Invalid(start)
            };
        }

        private X64Instruction ReadSum(int start)
        {
            // Each full word is paired with either a zero dword or its own
            // arithmetic sign mask. Both low and high pairs must be used once.
            ReadOnlySpan<byte> zero = [0x66, 0x0f, 0xef, 0xe4];
            bool signed = !_code[Position..].StartsWith(zero);
            if (!signed)
            {
                Position += zero.Length;
            }

            for (int i = 0; i < 4; i++)
            {
                if (signed)
                {
                    Expect([0x66, 0x0f, 0x6f, (byte)(0xe0 + i), 0x66, 0x0f, 0x72, 0xe4, 31]);
                }

                Expect([0x66, 0x0f, 0x6f, (byte)(0xe8 + i), 0x66, 0x0f, 0x62, (byte)(0xc4 + 8 * i),
                    0x66, 0x0f, 0x6a, 0xec, 0x66, 0x0f, 0xd4, (byte)(0xc5 + 8 * i)]);
            }

            // Add 0+1 and 2+3, combine them, swap the 64-bit halves and add.
            // MOVQ transfers the low 64-bit result to R9.
            Expect([0x66, 0x0f, 0xd4, 0xc1, 0x66, 0x0f, 0xd4, 0xd3, 0x66, 0x0f, 0xd4, 0xc2,
                0x66, 0x0f, 0x70, 0xc8, 0x4e, 0x66, 0x0f, 0xd4, 0xc1, 0x66, 0x49, 0x0f, 0x7e, 0xc1]);
            return new(SumWords, start, Width: 64, Signed: signed);
        }

        private X64Instruction ReadBytes(int start)
        {
            if (Position < _code.Length && _code[Position] == 0x66)
            {
                // From R10D double each byte and each word, then splat
                // the low dword. Extract the four masks with PMOVMSKB.
                Expect([0x66, 0x41, 0x0f, 0x6e, 0xe2, 0x66, 0x0f, 0x60, 0xe4,
                    0x66, 0x0f, 0x61, 0xe4, 0x66, 0x0f, 0x70, 0xe4, 0x00]);
                ReadComparisons();
                Expect([0x66, 0x0f, 0xd7, 0xc0, 0x66, 0x0f, 0xd7, 0xc9,
                    0x66, 0x0f, 0xd7, 0xd2, 0x66, 0x44, 0x0f, 0xd7, 0xcb]);
                // Combine into RAX in memory order and scan the low bits
                // first. BSF has an undefined result on zero. CMOVZ must
                // replace it with 64 before the result becomes observable.
                Expect([0xc1, 0xe1, 16, 0x09, 0xc8, 0x41, 0xc1, 0xe1, 16, 0x44, 0x09, 0xca,
                    0x48, 0xc1, 0xe2, 32, 0x48, 0x09, 0xd0, 0x4c, 0x0f, 0xbc, 0xc8,
                    0xb8, 64, 0, 0, 0, 0x4c, 0x0f, 0x44, 0xc8]);
                return new(FindByte, start);
            }

            Expect([0xb8]);
            uint mask = ReadUInt32();
            if (mask != (mask & 255) * 0x01010101)
            {
                throw Invalid(start);
            }

            // Broadcast the literal and compare all 64 bytes against it.
            Expect([0x66, 0x0f, 0x6e, 0xe0, 0x66, 0x0f, 0x70, 0xe4, 0x00]);
            ReadComparisons();
            // PADDB combines four masks. PSUBB from zero converts them to
            // counts 0..4. PSADBW against zero sums each half (at most 32).
            Expect([0x66, 0x0f, 0xfc, 0xc1, 0x66, 0x0f, 0xfc, 0xd3, 0x66, 0x0f, 0xfc, 0xc2,
                0x66, 0x0f, 0xef, 0xe4, 0x66, 0x0f, 0xef, 0xed,
                0x66, 0x0f, 0xf8, 0xe0, 0x66, 0x0f, 0xf6, 0xe5]);
            // Swap halves, add the counts, then MOVD the result to R9D.
            Expect([0x66, 0x0f, 0x70, 0xc4, 0x4e, 0x66, 0x0f, 0xd4, 0xc4, 0x66, 0x41, 0x0f, 0x7e, 0xc1]);
            return new(CountBytes, start, Constant: mask);
        }

        private void ReadComparisons() =>
            Expect([0x66, 0x0f, 0x74, 0xc4, 0x66, 0x0f, 0x74, 0xcc,
                0x66, 0x0f, 0x74, 0xd4, 0x66, 0x0f, 0x74, 0xdc]);
    }
}
