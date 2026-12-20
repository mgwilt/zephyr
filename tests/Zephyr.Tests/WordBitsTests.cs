using System;
using Zephyr.ProofChecking;

namespace Zephyr.Tests;

public sealed class WordBitsTests
{
    [Fact]
    public void ExtendsEveryWidthWithTheMostSignificantLiteralOrFalse()
    {
        Assert.Equal(-1, BooleanCircuit.False);
        Assert.Equal(128, BitVectors.MaxWidth);
        int[] input = Literals();
        int[] storage = new int[BitVectors.MaxWidth + 2];
        for (int width = 1; width <= BitVectors.MaxWidth; width++)
        {
            ReadOnlySpan<int> source = input.AsSpan(0, width);
            for (int size = width; size <= BitVectors.MaxWidth; size++)
            {
                Array.Clear(storage);
                Span<int> output = storage.AsSpan(1, size);
                WordBits.Extend(source, output, signed: true);
                Assert.True(output[..width].SequenceEqual(source));
                Assert.Equal(size - width, output[width..].Count(source[^1]));

                WordBits.Extend(source, output, signed: false);
                Assert.True(output[..width].SequenceEqual(source));
                Assert.Equal(size - width, output[width..].Count(BooleanCircuit.False));
                Assert.Equal(0, storage[0]);
                Assert.Equal(0, storage[size + 1]);
            }
        }
    }

    [Fact]
    public void PlacesTheLowWordFirstForEverySplitIncludingOverlappingInputs()
    {
        int[] input = Literals();
        int[] storage = new int[BitVectors.MaxWidth + 2];
        for (int size = 0; size <= BitVectors.MaxWidth; size++)
        {
            for (int split = 0; split <= size; split++)
            {
                ReadOnlySpan<int> low = input.AsSpan(0, split);
                ReadOnlySpan<int> high = input.AsSpan(0, size - split);
                Array.Clear(storage);
                Span<int> output = storage.AsSpan(1, size);
                WordBits.Concat(high, low, output);

                Assert.True(output[..split].SequenceEqual(low));
                Assert.True(output[split..].SequenceEqual(high));
                Assert.Equal(0, storage[0]);
                Assert.Equal(0, storage[size + 1]);
            }
        }

        Assert.Equal(Literals(), input);
    }

    private static int[] Literals()
    {
        var values = new int[BitVectors.MaxWidth];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = (i & 1) == 0 ? i + 2 : -(i + 2);
        }

        return values;
    }
}
