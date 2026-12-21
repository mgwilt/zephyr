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

    [Fact]
    public void RecognizesOnlyConcretePowersOfTwo()
    {
        Assert.Equal(1, BooleanCircuit.True);
        Assert.Equal(-1, WordBits.PowerOfTwo([]));
        int[] word = new int[BitVectors.MaxWidth];
        for (int width = 1; width <= word.Length; width++)
        {
            Span<int> divisor = word.AsSpan(0, width);
            divisor.Fill(BooleanCircuit.False);
            Assert.Equal(-1, WordBits.PowerOfTwo(divisor));
            for (int power = 0; power < width; power++)
            {
                divisor[power] = BooleanCircuit.True;
                Assert.Equal(power, WordBits.PowerOfTwo(divisor));
                if (width > 1)
                {
                    int other = (power + 1) % width;
                    foreach (int bit in new[] { 1, 2, -2, 0, int.MaxValue, int.MinValue })
                    {
                        divisor[other] = bit;
                        Assert.Equal(-1, WordBits.PowerOfTwo(divisor));
                    }

                    divisor[other] = BooleanCircuit.False;
                }

                divisor[power] = BooleanCircuit.False;
            }
        }
    }

    [Fact]
    public void DivisionByAnyConstantPowerSelectsTheExactOriginalLiterals()
    {
        var circuit = new BooleanCircuit(default);
        var vectors = new BitVectors(circuit);
        for (int width = 1; width <= BitVectors.MaxWidth; width++)
        {
            int[] input = vectors.Input(width);
            int[] divisor = BitVectors.Repeat(BooleanCircuit.False, width);
            int variables = circuit.VariableCount;
            for (int power = 0; power < width; power++)
            {
                divisor[power] = BooleanCircuit.True;
                int[] quotient = vectors.Divide(input, divisor, signed: false, remainder: false);
                int[] remainder = vectors.Divide(input, divisor, signed: false, remainder: true);
                Assert.True(quotient.AsSpan(0, width - power).SequenceEqual(input.AsSpan(power)));
                Assert.True(remainder.AsSpan(0, power).SequenceEqual(input.AsSpan(0, power)));
                Assert.Equal(power, quotient.AsSpan(width - power).Count(BooleanCircuit.False));
                Assert.Equal(width - power, remainder.AsSpan(power).Count(BooleanCircuit.False));
                divisor[power] = BooleanCircuit.False;
            }

            Assert.Equal(variables, circuit.VariableCount);
        }
    }

    [Fact]
    public void ShiftStagesComposeForEveryDistanceThroughSaturation()
    {
        for (int width = 1; width <= BitVectors.MaxWidth; width++)
        {
            var vectors = new BitVectors(new BooleanCircuit(default));
            int[] input = vectors.Input(width);
            int[] amount = new int[width];
            for (int distance = 0; distance <= width; distance++)
            {
                for (int bit = 0; bit < width; bit++)
                {
                    amount[bit] = bit < 8 && (distance & (1 << bit)) != 0 ? BooleanCircuit.True : BooleanCircuit.False;
                }

                CheckShift(vectors, input, amount, distance);
            }

            // The top distance bit alone always shifts the entire word out.
            Array.Fill(amount, BooleanCircuit.False);
            amount[^1] = BooleanCircuit.True;
            CheckShift(vectors, input, amount, width);
        }
    }

    private static void CheckShift(BitVectors vectors, int[] input, int[] amount, int distance)
    {
        int kept = input.Length - distance;
        int[] left = vectors.Shift(input, amount, left: true, signed: false);
        int[] right = vectors.Shift(input, amount, left: false, signed: false);
        int[] arithmetic = vectors.Shift(input, amount, left: false, signed: true);
        Assert.True(left.AsSpan(distance).SequenceEqual(input.AsSpan(0, kept)));
        Assert.True(right.AsSpan(0, kept).SequenceEqual(input.AsSpan(distance)));
        Assert.True(arithmetic.AsSpan(0, kept).SequenceEqual(input.AsSpan(distance)));
        Assert.Equal(distance, left.AsSpan(0, distance).Count(BooleanCircuit.False));
        Assert.Equal(distance, right.AsSpan(kept).Count(BooleanCircuit.False));
        Assert.Equal(distance, arithmetic.AsSpan(kept).Count(input[^1]));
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
