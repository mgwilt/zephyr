using System;
using static Zephyr.Contract;

namespace Zephyr.CSharp;

/// <summary>Search the monotone UTF-16 map emitted by the dialect parser.</summary>
internal static class SourceMap
{
    // The final entry is the end-of-file sentinel. These two boundary
    // conditions characterize the first match on a monotone map. Even a
    // malformed ordering cannot cause an out-of-bounds access or a hang.
    [Verified, Total, NoAlloc, Pure]
    internal static int LowerBound(ReadOnlySpan<int> offsets, int original)
    {
        Requires(offsets.Length > 0);
        Ensures(Result<int>() >= 0 && Result<int>() < offsets.Length);
        Ensures(Result<int>() == 0 || offsets[Result<int>() - 1] < original);
        Ensures(Result<int>() == offsets.Length - 1 || offsets[Result<int>()] >= original);

        int low = 0;
        int high = offsets.Length - 1;
        while (low != high)
        {
            Invariant(0 <= low && low <= high && high < offsets.Length);
            Invariant(low == 0 || offsets[low - 1] < original);
            Invariant(high == offsets.Length - 1 || offsets[high] >= original);
            Decreases(high - low);

            int middle = low + ((high - low) >> 1);
            if (offsets[middle] < original)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }
}
