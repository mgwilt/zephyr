using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Zephyr.Native.Arm64;

internal sealed partial class Assembler
{
    // x0..x16 keep fixed homes at the ABI and verification boundaries. The
    // lowering can name extra temporaries in slots 17..29. Reuse a physical
    // register only when the two values are never simultaneously live.
    // Slot 30 denotes the emitter's scratch value and has a home in x17.
    private void AllocateTemporaries(int[] live, bool[] remove, HashSet<int> branches)
    {
        const int FixedMask = (1 << FixedRegisters) - 1;
        const int TemporaryMask = (1 << Scratch) - 1 - FixedMask;
        int[] conflicts = new int[Scratch];
        int used = 0;
        foreach (int point in live)
        {
            int extra = point & TemporaryMask;
            used |= point;
            while (extra != 0)
            {
                int slot = BitOperations.TrailingZeroCount((uint)extra);
                conflicts[slot] |= point & ~(1 << slot);
                extra &= extra - 1;
            }
        }

        if ((used & ~FixedMask) == 0)
        {
            return;
        }

        int[] homes = Enumerable.Range(0, 32).ToArray();
        homes[Scratch] = FixedRegisters;
        int assigned = FixedMask | (1 << Scratch);
        foreach (int slot in Enumerable.Range(FixedRegisters, Scratch - FixedRegisters)
            .Where(slot => (used & (1 << slot)) != 0)
            .OrderByDescending(slot => BitOperations.PopCount((uint)conflicts[slot])))
        {
            int busy = conflicts[slot] & assigned;
            int free = (1 << (FixedRegisters + 1)) - 1;
            while (busy != 0)
            {
                int other = BitOperations.TrailingZeroCount((uint)busy);
                free &= ~(1 << homes[other]);
                busy &= busy - 1;
            }

            if (free == 0)
            {
                throw new InvalidOperationException("Cannot fit the live values in 18 caller-saved registers.");
            }

            homes[slot] = BitOperations.TrailingZeroCount((uint)free);
            assigned |= 1 << slot;
        }

        for (int i = 0; i < _words.Count; i++)
        {
            uint word = _words[i];
            if (remove[i] || word == 0xD65F03C0 || branches.Contains(i))
            {
                continue;
            }

            // Immediate fields can occupy the same bits as register operands.
            Map(0);
            if (UsesLeft(word))
            {
                Map(5);
            }

            if (UsesRight(word))
            {
                Map(16);
            }

            _words[i] = word;

            void Map(int shift)
            {
                int slot = (int)(word >> shift) & 31;
                word = RegisterRules.RewriteArm64(word, shift, homes[slot]);
            }
        }
    }
}
