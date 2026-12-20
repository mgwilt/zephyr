using System;
using System.Collections.Generic;
using System.Reflection.Metadata;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class CilOrderingTests
{
    [Fact]
    public void ChecksEveryFourVertexGraphAgainstTransitiveClosure()
    {
        // Represent each vertex by a switch with a return as its implicit
        // default. A mask gives every possible set of explicit edges.
        const int Count = 4;
        int[] reach = new int[Count];
        int[] rank = new int[2 * Count];
        var instructions = new Dictionary<int, CilInstruction>();
        for (int mask = 0; mask < 1 << (Count * Count); mask++)
        {
            instructions.Clear();
            for (int i = 0; i < Count; i++)
            {
                reach[i] = mask >> (i * Count) & 15;
                var targets = new List<int>();
                for (int j = 0; j < Count; j++)
                {
                    if ((reach[i] & (1 << j)) != 0)
                    {
                        targets.Add(2 * j);
                    }
                }

                int offset = 2 * i;
                instructions.Add(offset, new(offset, ILOpCode.Switch, 0, offset + 1, [.. targets]));
                instructions.Add(offset + 1, new(offset + 1, ILOpCode.Ret, 0, offset + 2, null));
            }

            for (int k = 0; k < Count; k++)
            {
                for (int i = 0; i < Count; i++)
                {
                    if ((reach[i] & (1 << k)) != 0)
                    {
                        reach[i] |= reach[k];
                    }
                }
            }

            bool cycle = false;
            for (int i = 0; i < Count; i++)
            {
                cycle |= (reach[i] & (1 << i)) != 0;
            }

            CilInstruction[]? order = CilInstruction.GetAcyclicOrder(instructions);
            Assert.Equal(cycle, order is null);
            if (order != null)
            {
                Array.Clear(rank);
                Assert.Equal(instructions.Count, order.Length);
                for (int i = 0; i < order.Length; i++)
                {
                    rank[order[i].Offset] = i + 1;
                }

                foreach (CilInstruction instruction in instructions.Values)
                {
                    int source = rank[instruction.Offset];
                    Assert.True(source > 0);
                    if (instruction.Code == ILOpCode.Switch)
                    {
                        Assert.True(rank[instruction.Next] > source);
                        Assert.All(instruction.Targets!, target => Assert.True(rank[target] > source));
                    }
                }
            }
        }
    }

    [Fact]
    public void DuplicateTargetsAndFallthroughRetainEveryPredecessor()
    {
        var graph = new Dictionary<int, CilInstruction>
        {
            [0] = new(0, ILOpCode.Switch, 0, 1, [1, 3, 3]),
            [1] = new(1, ILOpCode.Br, 2, 2, [2]),
            [2] = new(2, ILOpCode.Ret, 0, 3, null),
            [3] = new(3, ILOpCode.Br, 1, 4, [1])
        };

        CilInstruction[]? layout = CilInstruction.GetAcyclicOrder(graph);
        Assert.NotNull(layout);
        Assert.Equal([graph[0], graph[3], graph[1], graph[2]], layout);
        graph[2] = new(2, ILOpCode.Nop, 0, 3, null);
        Assert.Null(CilInstruction.GetAcyclicOrder(graph));
    }

    [Fact]
    public void UnrankedInvalidAndEqualOffsetsCannotAdvance()
    {
        int[] rank = [2, 0, 3, 1, 2];
        Assert.True(ControlFlow.Advances(rank, 0, -1, [2, 2]));
        Assert.True(ControlFlow.Advances(rank, 3, 0, [0, 2, 4]));
        Assert.False(ControlFlow.Advances(rank, 0, 2, [2, 4]));
        Assert.False(ControlFlow.Advances(rank, 1, 2, [2]));
        Assert.False(ControlFlow.Advances(rank, 3, 1, [2]));
        foreach (int invalid in new[] { int.MinValue, -2, rank.Length, int.MaxValue })
        {
            Assert.False(ControlFlow.Advances(rank, invalid, -1, []));
            Assert.False(ControlFlow.Advances(rank, 0, invalid, []));
            Assert.False(ControlFlow.Advances(rank, 0, -1, [2, invalid]));
        }
    }
}
