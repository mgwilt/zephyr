using System.Collections.Generic;
using System.Numerics;

namespace Zephyr.Native.Arm64;

internal sealed partial class Assembler
{
    // Iterate to a fixed point across loop back edges. Do not discard a
    // register definition until all successors have contributed their uses.
    // The ordinary optimizer uses 32 bits. Only oversized inline frames need
    // the same analysis over the larger virtual register set.
    private T[] AnalyzeLiveness<T>(Dictionary<int, (int Offset, int Label, Condition? Test)> branches,
        bool[] remove, bool expanded) where T : unmanaged, IBinaryInteger<T>
    {
        var live = new T[_words.Count + 1];
        bool changed;
        do
        {
            changed = false;
            for (int i = _words.Count - 1; i >= 0; i--)
            {
                T incoming = LiveBefore(i) | T.CreateChecked(_preserve.GetValueOrDefault(i));
                if (live[i] != incoming)
                {
                    live[i] = incoming;
                    changed = true;
                }
            }
        } while (changed);

        for (int i = 0; i < _words.Count; i++)
        {
            T destination = Mask(i, 0);
            if (destination != T.Zero && (live[i + 1] & destination) == T.Zero &&
                _words[i] != 0xD65F03C0 && !branches.ContainsKey(i) && !IsStore(_words[i]))
            {
                remove[i] = true;
            }
        }

        return live;

        T LiveBefore(int i)
        {
            uint word = _words[i];
            T next = live[i + 1];
            if (remove[i])
            {
                return next;
            }

            if (word == 0xD65F03C0)
            {
                return T.CreateChecked(_returnsPair ? 3 : 1);
            }

            if (branches.TryGetValue(i, out var branch))
            {
                return live[_labels[branch.Label]] | (branch.Test.HasValue ? next : T.Zero);
            }

            T destination = Mask(i, 0);
            if (IsStore(word))
            {
                return next | destination | Mask(i, 5) | Mask(i, 16);
            }

            if (destination != T.Zero && (next & destination) == T.Zero)
            {
                return next;
            }

            T inputs = UsesLeft(word) ? Mask(i, 5) : T.Zero;
            inputs |= UsesRight(word) ? Mask(i, 16) : T.Zero;
            inputs |= IsKeep(word) ? destination : T.Zero;
            return (next & ~destination) | inputs;
        }

        T Mask(int offset, int shift)
        {
            int slot = expanded ? ReadVirtualRegister(offset, shift) : (int)(_words[offset] >> shift & 31);
            return slot == (expanded ? VirtualZero : Zero) ? T.Zero : T.One << slot;
        }
    }
}
