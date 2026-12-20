using System;

namespace Zephyr;

/// <summary>Executable forms of the preconditions supported on generated entry points.</summary>
public static class Guard
{
    /// <summary>Returns true if no element is shared between the two views.</summary>
    public static bool Disjoint<T>(ReadOnlySpan<T> first, ReadOnlySpan<T> second) => !first.Overlaps(second);
}
