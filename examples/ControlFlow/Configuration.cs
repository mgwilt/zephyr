using System;
using Zephyr;
using static Zephyr.Contract;

namespace ControlFlow;

public static class Configuration
{
    [Verified, Pure]
    public static int ParseWorkers(int requested)
    {
        ThrowsWhen<ArgumentOutOfRangeException>(requested < 1 || requested > 64);
        Ensures(Result<int>() == requested);
        Ensures(Result<int>() >= 1 && Result<int>() <= 64);

        if (requested is < 1 or > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(requested), "Use between 1 and 64 workers.");
        }

        return requested;
    }

    [Verified, NoThrow, Pure]
    public static int ParseOrDefault(int requested)
    {
        Ensures(Result<int>() >= 1 && Result<int>() <= 64);
        return requested is >= 1 and <= 64 ? ParseWorkers(requested) : 1;
    }
}
