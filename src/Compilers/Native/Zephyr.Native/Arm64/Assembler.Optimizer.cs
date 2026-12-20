using System;
using System.Collections.Generic;
using System.Linq;

namespace Zephyr.Native.Arm64;

internal sealed partial class Assembler
{
    // Only the final bytes go to the instruction verifier. This pass can be
    // changed or disabled without moving the trust boundary.
    private void Optimize()
    {
        OptimizeRegisters();
        // Inlining can turn an argument into a known Boolean or produce
        // a second test of a comparison. Removing one test can expose the
        // preceding test when its materialized Boolean becomes dead.
        for (int i = 0; i < 4 && ThreadBranches(); i++)
        {
            OptimizeRegisters();
        }
    }

    private void OptimizeRegisters()
    {
        var branches = _branches.ToDictionary(b => b.Offset);
        var targets = _branches.Select(b => _labels[b.Label]).ToHashSet();
        var remove = new bool[_words.Count];
        HashSet<int> jumps = branches.Keys.ToHashSet();
        HashSet<int> stops = _branches.Where(b => b.Test == null).Select(b => b.Offset).ToHashSet();
        FoldConstants(jumps, stops, targets, remove);
        PropagateCopies(jumps, stops, targets);

        if (!_returnsPair)
        {
            FoldReturns(remove, targets);
        }

        int[] live = AnalyzeLiveness<int>(branches, remove, expanded: false);
        CoalesceCopies(live, remove, jumps, targets);
        AllocateTemporaries(live, remove, jumps);
        Compact(remove);
    }

    private void PropagateCopies(HashSet<int> branches, HashSet<int> stops, HashSet<int> targets)
    {
        var copies = new (int Source, bool Wide)?[32];
        for (int i = 0; i < _words.Count; i++)
        {
            uint word = _words[i];
            if (targets.Contains(i) || stops.Contains(i) || word == 0xD65F03C0)
            {
                Array.Clear(copies);
            }

            if (word == 0xD65F03C0 || branches.Contains(i))
            {
                continue;
            }

            bool wide = IsMemory(word) ? (word >> 30) == 3 : (word >> 31) != 0;
            if (UsesLeft(word) && !IsMemory(word))
            {
                Substitute(5);
            }

            if (UsesRight(word))
            {
                Substitute(16);
            }

            if (IsStore(word))
            {
                Substitute(0);
                _words[i] = word;
                continue;
            }

            _words[i] = word;
            int destination = (int)(word & 31);
            if (destination == Zero)
            {
                continue;
            }

            for (int r = 0; r < copies.Length; r++)
            {
                if (r == destination || copies[r]?.Source == destination)
                {
                    copies[r] = null;
                }
            }

            if (IsCopy(word))
            {
                copies[destination] = ((int)((word >> 16) & 31), wide);
            }
            else if ((word & 0x7FFFFFE0u) == 0x52800000)
            {
                copies[destination] = (Zero, true);
            }

            void Substitute(int shift)
            {
                int operand = (int)((word >> shift) & 31);
                if (copies[operand] is { } copy && (!wide || copy.Wide || shift == 16 && IsMemory(word)) &&
                    !(copy.Source == Zero && IsImmediate(word)))
                {
                    word = RegisterRules.RewriteArm64(word, shift, copy.Source);
                }
            }
        }
    }

    private void FoldReturns(bool[] remove, HashSet<int> targets)
    {
        for (int i = 1; i < _words.Count; i++)
        {
            if (_words[i] != 0xD65F03C0 || !IsCopy(_words[i - 1]) || (_words[i - 1] & 31) != 0)
            {
                continue;
            }

            uint copy = _words[i - 1];
            uint source = (copy >> 16) & 31;
            if (source == 0)
            {
                remove[i - 1] = true;
            }
            else if (i >= 2 && source != Zero && !remove[i - 2] && !targets.Contains(i - 1))
            {
                uint previous = _words[i - 2];
                if ((previous & 31) == source && !IsKeep(previous) && !IsStore(previous) && previous >> 31 == copy >> 31)
                {
                    _words[i - 2] = previous & ~31u;
                    remove[i - 1] = true;
                }
            }
        }
    }

    private void Compact(bool[] remove)
    {
        int[] relocated = new int[_words.Count + 1];
        int position = 0;
        for (int i = 0; i < _words.Count; i++)
        {
            relocated[i] = position;
            if (!remove[i])
            {
                _words[position++] = _words[i];
            }
        }

        relocated[^1] = position;
        _words.RemoveRange(position, _words.Count - position);
        if (_preserve.Count != 0)
        {
            var preserve = _preserve.ToArray();
            _preserve.Clear();
            foreach ((int at, int registers) in preserve)
            {
                int target = relocated[at];
                _preserve[target] = _preserve.GetValueOrDefault(target) | registers;
            }
        }

        foreach (int label in _labels.Keys.ToArray())
        {
            _labels[label] = relocated[_labels[label]];
        }

        for (int i = 0; i < _branches.Count; i++)
        {
            var branch = _branches[i];
            _branches[i] = (relocated[branch.Offset], branch.Label, branch.Test);
        }
    }

    private static bool IsCopy(uint word) => (word & 0x7FE0FFE0) == 0x2A0003E0;
    private static bool IsStore(uint word) => (word & 0x3FE0EC00) == 0x38204800;
    private static bool IsMemory(uint word) => (word & 0x3F20EC00) == 0x38204800;
    private static bool IsKeep(uint word) => (word & 0x7F800000) == 0x72800000;
    private static bool UsesLeft(uint word) => (word & 0x7F800000) is not (0x52800000 or 0x72800000);
    private static bool IsImmediate(uint word) => (word & 0x1F800000) == 0x11000000;
    private static bool UsesRight(uint word) => UsesLeft(word) && !IsImmediate(word) &&
        (word & 0x7F000000) is not (0x13000000 or 0x53000000 or 0x5A000000);
}
