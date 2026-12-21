using System.Numerics;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class BufferLayoutTests
{
    [Fact]
    public void ReservesExactlyTheWordsTouchedByEveryValidByteCount()
    {
        for (int bytes = 1; bytes <= 136; bytes++)
        {
            Assert.Equal(1 + (bytes - 1) / sizeof(ulong), BufferLayout.WordCount(bytes));
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(32)]
    [InlineData(64)]
    public void EveryBitBelongsToExactlyOneField(int width)
    {
        Assert.Equal(width, 1 << (int)BufferLayout.ShiftScale(width));
        var covered = new ulong[17];
        for (int index = 0; index < 1088 / width; index++)
        {
            var (word, shift, mask) = BufferLayout.Field(index, width);
            Assert.Equal(index * width / 64, word);
            Assert.Equal(index * width % 64, shift);
            Assert.Equal(width, BitOperations.PopCount(mask));
            Assert.Equal(0UL, covered[word] & mask);
            Assert.Equal(ulong.MaxValue >> (64 - width), mask >> shift);
            covered[word] |= mask;
        }

        Assert.All(covered, word => Assert.Equal(ulong.MaxValue, word));
    }
}
