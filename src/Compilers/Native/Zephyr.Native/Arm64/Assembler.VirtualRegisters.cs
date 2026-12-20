using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Zephyr.Native.Arm64;

internal sealed partial class Assembler
{
    internal const int VirtualZero = 127;
    internal const int VirtualScratch = 126;

    // Preserve an out-of-range operand next to its A64 word. A placeholder
    // occupies the five-bit register field until the instruction graph is
    // complete. Small methods never allocate the side table.
    private Dictionary<(int Offset, int Shift), int>? _extensions;

    private uint EncodeRegisters(int destination, int left, int right) =>
        EncodeRegister(destination, 0) | EncodeRegister(left, 5) | EncodeRegister(right, 16);

    private uint EncodeRegister(int register, int shift)
    {
        if (_extendedRegisters && register >= Scratch)
        {
            if (register < VirtualScratch)
            {
                (_extensions ??= []).Add((_words.Count, shift), register);
                register = Scratch;
            }
            else
            {
                register = register switch
                {
                    VirtualZero => Zero,
                    VirtualScratch => Scratch,
                    _ => throw new ArgumentOutOfRangeException(nameof(register))
                };
            }
        }

        if ((uint)register > Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(register));
        }

        return (uint)register << shift;
    }

    private int ReadVirtualRegister(int offset, int shift) =>
        (int)(_words[offset] >> shift & 31) switch
        {
            Zero => VirtualZero,
            Scratch => _extensions!.GetValueOrDefault((offset, shift), VirtualScratch),
            int register => register
        };

    private void CompactVirtualRegisters()
    {
        var branches = _branches.ToDictionary(b => b.Offset);
        var remove = new bool[_words.Count];
        var live = AnalyzeLiveness<UInt128>(branches, remove, expanded: true);
        int[] homes = AssignVirtualRegisters(live);
        for (int i = 0; i < _words.Count; i++)
        {
            uint word = _words[i];
            if (remove[i] || word == 0xD65F03C0 || branches.ContainsKey(i))
            {
                continue;
            }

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
                int home = homes[ReadVirtualRegister(i, shift)];
                word = RegisterRules.RewriteArm64(word, shift, home);
            }
        }

        _extensions = null;
        Compact(remove);
    }

    private static int[] AssignVirtualRegisters(UInt128[] live)
    {
        const int FixedMask = (1 << FixedRegisters) - 1;
        UInt128 temporaries = ((UInt128.One << VirtualScratch) - 1) & ~(UInt128)FixedMask;
        var conflicts = new UInt128[VirtualScratch];
        UInt128 used = 0;
        foreach (UInt128 point in live)
        {
            used |= point;
            UInt128 extra = point & temporaries;
            while (extra != 0)
            {
                int slot = (int)UInt128.TrailingZeroCount(extra);
                conflicts[slot] |= point & ~(UInt128.One << slot);
                extra &= extra - 1;
            }
        }

        // Keep ABI registers and loop observations fixed. Use ordinary
        // temporary slots first. A later pass allocates physical registers
        // after constant folding and copy elimination have reduced pressure.
        int[] homes = Enumerable.Range(0, VirtualZero + 1).ToArray();
        homes[VirtualZero] = Zero;
        homes[VirtualScratch] = Scratch;
        UInt128 assigned = FixedMask;
        foreach (int slot in Enumerable.Range(FixedRegisters, VirtualScratch - FixedRegisters)
            .Where(s => (used & (UInt128.One << s)) != 0)
            .OrderByDescending(s => UInt128.PopCount(conflicts[s])))
        {
            UInt128 busy = conflicts[slot] & assigned;
            uint free = (1u << Scratch) - 1;
            while (busy != 0)
            {
                int other = (int)UInt128.TrailingZeroCount(busy);
                free &= ~(1u << homes[other]);
                busy &= busy - 1;
            }

            if (free == 0)
            {
                throw new InvalidOperationException("Cannot compact the live values into the A64 operand fields.");
            }

            uint preferred = free & ~(uint)FixedMask;
            homes[slot] = BitOperations.TrailingZeroCount(preferred == 0 ? free : preferred);
            assigned |= UInt128.One << slot;
        }

        return homes;
    }
}
