using System;
using System.Collections.Generic;
using System.Numerics;

namespace Zephyr.Native.Arm64;

internal sealed partial class Assembler
{
    // Track a conservative upper bound on the number of significant bits.
    // An unsigned byte load followed by a CIL widening need not mask again.
    // Facts are local to a straight-line region. No predecessor is privileged
    // at a branch target, including the entry to a loop.
    private void FoldConstants(HashSet<int> branches, HashSet<int> stops, HashSet<int> targets, bool[] remove)
    {
        var widths = new int[32];
        var constants = new uint?[32];
        Reset();
        for (int i = 0; i < _words.Count; i++)
        {
            uint word = _words[i];
            if (targets.Contains(i) || stops.Contains(i) || word == 0xD65F03C0)
            {
                Reset();
            }

            if (word == 0xD65F03C0 || branches.Contains(i))
            {
                continue;
            }

            int destination = (int)(word & 31);
            int left = (int)(word >> 5 & 31);
            int right = (int)(word >> 16 & 31);
            if (left != Zero && constants[right] is uint immediate && immediate is > 0 and <= 4095)
            {
                uint opcode = (word & 0x7FE0FC00) switch
                {
                    0x0B000000 when destination != Zero => 0x11000000,
                    0x4B000000 when destination != Zero => 0x51000000,
                    0x6B000000 when destination == Zero => 0x71000000,
                    _ => 0
                };
                if (opcode != 0)
                {
                    word = (word & 0x800003FF) | opcode | (immediate << 10);
                }
            }

            _words[i] = word;
            if (destination == Zero || IsStore(word))
            {
                continue;
            }

            int width = (word >> 31) == 0 ? 32 : 64;
            uint? literal = null;
            if ((word & 0x7FE00000) == 0x52800000)
            {
                uint value = word >> 5 & 0xFFFF;
                literal = value;
                width = 32 - BitOperations.LeadingZeroCount(value);
            }
            else if (IsMemory(word))
            {
                width = (word & 0x800000) == 0 ? 8 << (int)(word >> 30) : 32;
            }
            else if ((word & 0xFFFF0FE0) == 0x1A9F07E0)
            {
                width = 1;
            }
            else if (IsCopy(word))
            {
                width = Math.Min(width, widths[right]);
                literal = constants[right];
            }
            else if ((word & 0xFFFF0000) is 0x53000000 or 0xD3400000 or 0x13000000 or 0x93400000)
            {
                int bits = (int)(word >> 10 & 63) + 1;
                bool signed = (word & 0x40000000) == 0;
                if (widths[left] < bits || !signed && widths[left] == bits)
                {
                    // A 64-bit copy preserves an already zero-extended input.
                    // Use W when it is sufficient, to ease copy propagation.
                    width = widths[left];
                    literal = constants[left];
                    _words[i] = Wide(width > 32) | 0x2A0003E0u | ((uint)left << 16) | (uint)destination;
                    remove[i] = destination == left;
                }
                else if (!signed)
                {
                    width = bits;
                }
            }

            widths[destination] = width;
            constants[destination] = literal;
        }

        void Reset()
        {
            Array.Fill(widths, 64);
            Array.Clear(constants);
            widths[Zero] = 0;
            constants[Zero] = 0;
        }
    }

    // Replace "add w5,w4,#1; mov w4,w5" by "add w4,w4,#1" when
    // the temporary dies at the copy. Permit unrelated instructions between
    // the definition and the move, including parallel tuple assignments.
    private void CoalesceCopies(int[] live, bool[] remove, HashSet<int> branches, HashSet<int> targets)
    {
        for (int i = 1; i < _words.Count; i++)
        {
            uint copy = _words[i];
            if (remove[i] || !IsCopy(copy))
            {
                continue;
            }

            int source = (int)(copy >> 16 & 31);
            int destination = (int)(copy & 31);
            if (source == Zero || destination == Zero || (live[i + 1] & (1 << source)) != 0)
            {
                continue;
            }

            for (int j = i - 1; j >= 0 && i - j <= 16; j--)
            {
                uint producer = _words[j];
                if (targets.Contains(j + 1) || _preserve.ContainsKey(j + 1) ||
                    branches.Contains(j) || producer == 0xD65F03C0)
                {
                    break;
                }

                if (remove[j])
                {
                    continue;
                }

                if ((producer & 31) == source && !IsStore(producer))
                {
                    if (!IsKeep(producer) && producer >> 31 == copy >> 31)
                    {
                        _words[j] = producer & ~31u | (uint)destination;
                        for (int k = j + 1; k <= i; k++)
                        {
                            live[k] = live[k] & ~(1 << source) | (1 << destination);
                        }

                        remove[i] = true;
                    }

                    break;
                }

                if (Touches(producer & 31) || UsesLeft(producer) && Touches(producer >> 5 & 31) ||
                    UsesRight(producer) && Touches(producer >> 16 & 31))
                {
                    break;
                }
            }

            bool Touches(uint slot) => slot == source || slot == destination;
        }
    }
}
