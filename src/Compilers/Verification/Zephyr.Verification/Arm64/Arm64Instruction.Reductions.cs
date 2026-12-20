using System;
using System.IO;
using static Zephyr.Verification.Arm64Operation;

namespace Zephyr.Verification;

internal readonly partial record struct Arm64Instruction
{
    public int Words => Operation switch
    {
        SumSigned or SumUnsigned => 12,
        CountBytes => 16,
        FindByte => 17,
        _ => 1
    };

    // Recognize complete straight-line reductions as units. No other
    // instruction may consume or modify their temporary vector registers.
    // The marker is recovered from the actual MOVI, including all eight bits.
    public static Arm64Instruction[] DecodeBody(ReadOnlySpan<uint> words, bool allowLoop)
    {
        var code = new Arm64Instruction[words.Length];
        for (int i = 0; i < words.Length; i++)
        {
            Arm64Instruction op = words[i] switch
            {
                0x8B234006 or 0x8B234806 => DecodeReduction(words[i..]),
                _ => Decode(words[i], i, words.Length, allowLoop)
            };
            code[i] = op;
            for (int j = 1; j < op.Words; j++)
            {
                code[++i] = new(Interior, words[i]);
            }
        }

        for (int i = 0; i < code.Length; i++)
        {
            if (code[i].Operation is Branch or BranchConditional && code[i + code[i].Displacement].Operation == Interior)
            {
                throw new InvalidDataException("A branch cannot enter the middle of an Arm64 reduction.");
            }
        }

        return code;
    }

    private static Arm64Instruction DecodeReduction(ReadOnlySpan<uint> words)
    {
        // LD4 de-interleaves 64 bytes. Compare with W2 and pack four
        // adjacent flags per nibble, then two nibbles per byte. RBIT
        // followed by CLZ finds the first match with a sentinel of 64.
        ReadOnlySpan<uint> search = [0x8B234006, 0x4C4000C0, 0x4E010C44,
            0x6E248C00, 0x6E248C21, 0x6E248C42, 0x6E248C63, 0x6F095420, 0x6F095462,
            0x6F0A5440, 0x4F00E5E4, 0x4E241C00, 0x6F1C1400, 0x0E212800, 0x9E660005,
            0xDAC000A5, 0xDAC010A5];
        if (words.StartsWith(search))
        {
            return new(FindByte, words[0]);
        }

        // ADD X6, X0, W3, UXTW {#2}, then load Q0..Q3 at byte
        // displacements 0, 16, 32 and 48. None of these words sets NZCV.
        ReadOnlySpan<uint> loads = [0x3DC000C0, 0x3DC004C1, 0x3DC008C2, 0x3DC00CC3];
        if (!words[1..].StartsWith(loads))
        {
            throw new InvalidDataException("Expected four consecutive vector loads.");
        }

        if (words[0] == 0x8B234806)
        {
            // Widen adjacent pairs, accumulate the second pair of vectors,
            // add the two partial sums, horizontally add into D0 and move to X5.
            ReadOnlySpan<uint> signed = [0x4EA02800, 0x4EA02821, 0x4EA06840, 0x4EA06861,
                0x4EE18400, 0x5EF1B800, 0x9E660005];
            ReadOnlySpan<uint> unsigned = [0x6EA02800, 0x6EA02821, 0x6EA06840, 0x6EA06861,
                0x4EE18400, 0x5EF1B800, 0x9E660005];
            if (words[5..].StartsWith(signed))
            {
                return new(SumSigned, words[0]);
            }

            if (words[5..].StartsWith(unsigned))
            {
                return new(SumUnsigned, words[0]);
            }
        }
        else if (words.Length >= 16 && (words[5] & 0xFFF8FC1F) == 0x4F00E404)
        {
            // Compare four vectors to V4, sum the masks as bytes,
            // negate the resulting low byte and zero-extend it into W5.
            ReadOnlySpan<uint> compare = [0x6E248C00, 0x6E248C21, 0x6E248C42, 0x6E248C63,
                0x4E218400, 0x4E238442, 0x4E228400, 0x4E31B800, 0x2E20B800, 0x0E013C05];
            if (words[6..].StartsWith(compare))
            {
                return new(CountBytes, words[5]);
            }
        }

        throw new InvalidDataException("Unknown or truncated Arm64 reduction.");
    }
}
