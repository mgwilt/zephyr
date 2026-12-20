using System;
using System.Collections.Generic;
using System.Linq;

namespace Zephyr.Native.Arm64;

internal sealed partial class Assembler
{
    private sealed class Block(int id, List<uint> words, int next, int? taken, Condition? test)
    {
        public int Id { get; } = id;
        public List<uint> Words { get; } = words;
        public int Next { get; private set; } = next;
        public int? Taken { get; private set; } = taken;
        public Condition? Test { get; private set; } = test;

        public bool Redirect(int from, int to)
        {
            if (Id >= from || from >= to)
            {
                return false;
            }

            bool changed = Next == from || Taken == from;
            Next = Next == from ? to : Next;
            Taken = Taken == from ? to : Taken;
            return changed;
        }

        // Fold "cmp value, #0; b.eq/ne" if the value comes from a constant
        // or a comparison whose flags are still available. Leave the value
        // itself in place. Liveness decides whether it can be removed.
        public bool FoldTest()
        {
            if (Test is not (Condition.Equal or Condition.NotEqual) || Words.Count == 0 ||
                (Words[^1] & 0xFFFFFC1Fu) != 0x6B1F001Fu)
            {
                return false;
            }

            bool positive = Test == Condition.NotEqual;
            int slot = (int)(Words[^1] >> 5 & 31);
            bool flags = true;
            bool narrow = false;
            for (int i = Words.Count - 2; i >= 0 && slot != Zero; i--)
            {
                uint word = Words[i];
                if (IsCompare(word))
                {
                    flags = false;
                    continue;
                }

                if (IsStore(word) || (word & 31) != slot)
                {
                    continue;
                }

                if (IsCopy(word))
                {
                    slot = (int)(word >> 16 & 31);
                    continue;
                }

                if ((word & 0xFFFFFC00) == 0x53001C00) // uxtb
                {
                    narrow = true;
                    slot = (int)(word >> 5 & 31);
                    continue;
                }

                if ((word & 0x7FE00000) == 0x52800000) // movz with no shift
                {
                    uint value = word >> 5 & (narrow ? 255u : 65535u);
                    Simplify((value != 0) == positive);
                    return true;
                }

                if (flags && (word & 0xFFFF0FE0) == 0x1A9F07E0) // cset
                {
                    Test = (Condition)(((word >> 12) & 15) ^ (positive ? 1u : 0u));
                    Words.RemoveAt(Words.Count - 1);
                    return true;
                }

                return false;
            }

            if (slot != Zero)
            {
                return false;
            }

            Simplify(!positive);
            return true;
        }

        private void Simplify(bool taken)
        {
            Next = taken ? Taken!.Value : Next;
            Taken = null;
            Test = null;
            Words.RemoveAt(Words.Count - 1);
        }
    }

    // A common inlining pattern has several paths producing an approval
    // bit and an immediate test at their join. Duplicate a short join only
    // if each predecessor can eliminate that test. Never copy memory effects
    // or move a branch across an entry, loop guard or back edge.
    private bool ThreadBranches()
    {
        if (_branches.Count == 0)
        {
            return false;
        }

        Dictionary<int, Block> blocks = GetBlocks();
        if (blocks.Values.Any(UsesIncomingFlags))
        {
            return false;
        }

        bool changed = false;
        var incoming = new Dictionary<int, List<Block>>();
        foreach (Block block in blocks.Values)
        {
            AddEdge(block.Next, block);
            if (block.Taken is int alternate)
            {
                AddEdge(alternate, block);
            }
        }

        int budget = _words.Count / 2;
        foreach (Block join in blocks.Values.OrderBy(b => b.Id).ToArray())
        {
            if (join.Test is not (Condition.Equal or Condition.NotEqual) || join.Id == 0 ||
                join.Taken <= join.Id || join.Next <= join.Id || _preserve.ContainsKey(join.Id) ||
                join.Words.Count is < 1 or > 8 || join.Words.Any(IsMemory) ||
                !incoming.TryGetValue(join.Id, out List<Block>? sources) || sources.Count < 2 ||
                sources.Count * join.Words.Count > budget ||
                sources.Any(b => b.Id >= join.Id || b.Test != null || b.Next != join.Id || !blocks.ContainsKey(b.Id)))
            {
                continue;
            }

            var replacements = new List<Block>();
            foreach (Block source in sources)
            {
                var copy = new Block(source.Id, [.. source.Words, .. join.Words], join.Next, join.Taken, join.Test);
                if (!copy.FoldTest())
                {
                    break;
                }

                replacements.Add(copy);
            }

            if (replacements.Count == sources.Count)
            {
                foreach (Block replacement in replacements)
                {
                    blocks[replacement.Id] = replacement;
                }

                blocks.Remove(join.Id);
                changed = true;
                budget -= sources.Count * join.Words.Count;
                // Other incoming sets can have changed. Rebuild them on
                // the next pass instead of relying on the old graph.
                break;
            }
        }

        if (!changed)
        {
            foreach (Block block in blocks.Values)
            {
                if (block.Taken > block.Id && !_preserve.ContainsKey(block.Id))
                {
                    changed |= block.FoldTest();
                }
            }
        }

        // Removing dead moves can leave a forward jump as a block's
        // only effect. Retarget both explicit and fallthrough predecessors.
        // Recompute reachability before selecting the branch direction.
        if (!changed)
        {
            foreach (Block empty in blocks.Values)
            {
                if (empty.Words.Count == 0 && empty.Test == null && empty.Next > empty.Id &&
                    !_preserve.ContainsKey(empty.Id) && incoming.TryGetValue(empty.Id, out var sources))
                {
                    foreach (Block source in sources)
                    {
                        changed |= source.Redirect(empty.Id, empty.Next);
                    }
                }
            }
        }

        if (changed)
        {
            EmitBlocks(blocks);
        }

        return changed;

        void AddEdge(int id, Block block)
        {
            if (!incoming.TryGetValue(id, out var list))
            {
                incoming.Add(id, list = []);
            }

            list.Add(block);
        }
    }

    private Dictionary<int, Block> GetBlocks()
    {
        var starts = new SortedSet<int>(_preserve.Keys) { 0, _words.Count };
        var edges = _branches.ToDictionary(b => b.Offset);
        foreach ((int site, int target, _) in _branches)
        {
            starts.Add(_labels[target]);
            starts.Add(site + 1);
        }

        for (int i = 0; i < _words.Count; i++)
        {
            if (_words[i] == 0xD65F03C0)
            {
                starts.Add(i + 1);
            }
        }

        var result = new Dictionary<int, Block>();
        int from = 0;
        foreach (int to in starts.Skip(1))
        {
            bool jump = edges.TryGetValue(to - 1, out var edge);
            int next = _words[to - 1] == 0xD65F03C0 ? -1 : jump && !edge.Test.HasValue ? _labels[edge.Label] : to;
            int? alternate = edge.Test.HasValue ? _labels[edge.Label] : null;
            List<uint> words = _words.GetRange(from, to - from - (jump ? 1 : 0));
            result.Add(from, new Block(from, words, next, alternate, edge.Test));
            from = to;
        }

        return result;
    }

    private static bool IsCompare(uint word) =>
        (word & 0x7FE0FC1F) == 0x6B00001F || (word & 0x7FC0001F) == 0x7100001F;

    private static bool UsesIncomingFlags(Block block)
    {
        foreach (uint word in block.Words)
        {
            if (IsCompare(word))
            {
                return false;
            }

            if ((word & 0x7FE00C00) == 0x1A800000 || (word & 0xFFFF0FE0) == 0x1A9F07E0)
            {
                return true;
            }
        }

        return block.Test != null;
    }

    private void EmitBlocks(Dictionary<int, Block> blocks)
    {
        var reachable = new HashSet<int>();
        var work = new Stack<int>();
        work.Push(0);
        while (work.TryPop(out int id))
        {
            if (id < 0 || !reachable.Add(id))
            {
                continue;
            }

            Block block = blocks[id];
            work.Push(block.Next);
            if (block.Taken is int target)
            {
                work.Push(target);
            }
        }

        var preserve = new Dictionary<int, int>(_preserve);
        _preserve.Clear();
        _words.Clear();
        _labels.Clear();
        _branches.Clear();
        int[] order = reachable.Order().ToArray();
        for (int i = 0; i < order.Length; i++)
        {
            Block block = blocks[order[i]];
            Label(block.Id);
            if (preserve.TryGetValue(block.Id, out int live))
            {
                _preserve[_words.Count] = live;
            }

            _words.AddRange(block.Words);
            int following = i + 1 < order.Length ? order[i + 1] : -1;
            if (block.Taken is int taken)
            {
                if (taken == following && block.Next > block.Id)
                {
                    Branch(block.Next, (Condition)((int)block.Test!.Value ^ 1));
                    continue;
                }

                Branch(taken, block.Test);
            }

            if (block.Next != following && block.Next >= 0)
            {
                Branch(block.Next);
            }
        }
    }
}
