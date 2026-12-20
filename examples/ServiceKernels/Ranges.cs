using Zephyr;
using static Zephyr.Contract;

namespace ServiceKernels;

public static class Ranges
{
    [Verified, Total, NoAlloc, Pure]
    public static uint Midpoint(uint start, uint end)
    {
        Ensures((ulong)Result<uint>() == ((ulong)start + end) / 2);

        if (start < end)
        {
            return start + ((end - start) >> 1);
        }

        return end + ((start - end) >> 1);
    }

    [Verified, Total, NoAlloc, Pure]
    public static int RingSuccessor(int index, int capacity)
    {
        Requires(index >= 0 && index < capacity);
        Ensures(Result<int>() >= 0 && Result<int>() < capacity);
        Ensures(Result<int>() == (index == capacity - 1 ? 0 : index + 1));

        int next = checked(index + 1);
        return next == capacity ? 0 : next;
    }
}
