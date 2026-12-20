using Zephyr;
using static Zephyr.Contract;

namespace Buffers;

public static class Lookup
{
    // A quantified contract establishes that a returned index is the first match.
    [Verified, Total, NoAlloc, Pure]
    public static int FirstMatch(int[] items, int key)
    {
        Requires(items != null);
        Ensures(Result<int>() == -1 || Result<int>() >= 0 &&
            Result<int>() < items.Length && items[Result<int>()] == key);
        Ensures(ForAll(0, Result<int>() == -1 ? items.Length : Result<int>(), j => items[j] != key));

        for (int i = 0; i < items.Length; i++)
        {
            if (items[i] == key)
            {
                return i;
            }
        }

        return -1;
    }
}
