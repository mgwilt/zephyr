using System;
using System.Diagnostics;

namespace Zephyr;

/// <summary>
/// Specification vocabulary for verified C#. Calls to specification statements are
/// omitted by the C# compiler. The verifier reads the bound expressions before emit.
/// </summary>
public static class Contract
{
    private const string Marker = "ZEPHYR_SPECIFICATIONS_ONLY";

    /// <summary>States a fact every caller must establish before entering the method.</summary>
    [Conditional(Marker)]
    public static void Requires(bool condition) => throw SpecificationOnly();

    /// <summary>Requires a parameter predicate on entry and preserves it through subsequent assignments.</summary>
    [Conditional(Marker)]
    public static void RequiresRefinement<T>(T parameter, bool condition) => throw SpecificationOnly();

    /// <summary>States a fact the method must establish at every normal return.</summary>
    [Conditional(Marker)]
    public static void Ensures(bool condition) => throw SpecificationOnly();

    /// <summary>Requires equal results for all valid inputs with the same entry observation.</summary>
    [Conditional(Marker)]
    public static void DependsOn<T>(T observation) => throw SpecificationOnly();

    /// <summary>Allows exactly the specified exception when the entry condition holds.</summary>
    [Conditional(Marker)]
    public static void ThrowsWhen<TException>(bool condition) where TException : Exception => throw SpecificationOnly();

    /// <summary>States an obligation on the final store for this exact declared exceptional exit.</summary>
    [Conditional(Marker)]
    public static void EnsuresOnThrow<TException>(bool condition) where TException : Exception => throw SpecificationOnly();

    /// <summary>Requires a fact at the current program point.</summary>
    [Conditional(Marker)]
    public static void Assert(bool condition) => throw SpecificationOnly();

    /// <summary>Preserves a local predicate at declaration, on assignments and across loop iterations.</summary>
    [Conditional(Marker)]
    public static void Refine<T>(T local, bool condition) => throw SpecificationOnly();

    /// <summary>Requires the immediately following statement to call a lemma.</summary>
    [Conditional(Marker)]
    public static void Prove() => throw SpecificationOnly();

    /// <summary>Introduces or updates a proof-only local using a single Bind call.</summary>
    [Conditional(Marker)]
    public static void Ghost(bool binding) => throw SpecificationOnly();

    /// <summary>Names the target and expression of a ghost assignment. Valid only inside Ghost.</summary>
    public static bool Bind<T>(out T target, T value) where T : allows ref struct => throw SpecificationOnly();

    /// <summary>States a fact true at the loop head before every condition test.</summary>
    [Conditional(Marker)]
    public static void Invariant(bool condition) => throw SpecificationOnly();

    /// <summary>Gives a nonnegative measure that must strictly decrease on every back edge.</summary>
    [Conditional(Marker)]
    public static void Decreases<T>(T measure) => throw SpecificationOnly();

    /// <summary>Names a buffer the method may write. All other buffers are read-only by default.</summary>
    [Conditional(Marker)]
    public static void Modifies<T>(T buffer) where T : allows ref struct => throw SpecificationOnly();

    /// <summary>Identifies the exact entry view returned by a span-valued method.</summary>
    [Conditional(Marker)]
    public static void Borrows<T>(T view) where T : allows ref struct => throw SpecificationOnly();

    /// <summary>Transfers a buffer binding to the immediately preceding local declaration.</summary>
    [Conditional(Marker)]
    public static void Move<T>(T destination) where T : allows ref struct => throw SpecificationOnly();

    /// <summary>Lends storage to a span local until the end of its containing block.</summary>
    [Conditional(Marker)]
    public static void Borrow<T>(T local) where T : allows ref struct => throw SpecificationOnly();

    /// <summary>Denotes the method result in a postcondition.</summary>
    public static T Result<T>() where T : allows ref struct => throw SpecificationOnly();

    /// <summary>The number of iterations completed in the innermost foreach loop.</summary>
    public static int Iteration() => throw SpecificationOnly();

    /// <summary>Evaluates a specification expression in the method entry state.</summary>
    public static T Old<T>(T expression) where T : allows ref struct => throw SpecificationOnly();

    /// <summary>True when the specified ranges share no element.</summary>
    public static bool Disjoint<T>(ReadOnlySpan<T> first, ReadOnlySpan<T> second) => throw SpecificationOnly();

    /// <summary>True when the first buffer starts with all elements of the second.</summary>
    public static bool PrefixEquals<T>(ReadOnlySpan<T> buffer, ReadOnlySpan<T> prefix) => throw SpecificationOnly();

    /// <summary>True when every element at or after start equals its method-entry value.</summary>
    public static bool UnchangedFrom<T>(ReadOnlySpan<T> buffer, int start) => throw SpecificationOnly();

    /// <summary>True when every element of the given buffer equals value.</summary>
    public static bool AllEqual<T>(ReadOnlySpan<T> buffer, T value) => throw SpecificationOnly();

    /// <summary>Counts elements equal to value in the supplied view.</summary>
    public static int CountOf<T>(ReadOnlySpan<T> values, T value) => throw SpecificationOnly();

    /// <summary>Computes the mathematical sum of integral elements up to 32 bits wide.</summary>
    public static long Sum<T>(ReadOnlySpan<T> values) => throw SpecificationOnly();

    /// <summary>Quantifies over the half-open interval [start, end).</summary>
    public static bool ForAll(int start, int end, Func<int, bool> predicate) => throw SpecificationOnly();

    /// <summary>Passes the index and a view to the predicate without capturing the span.</summary>
    public static bool ForAll<T>(int start, int end, ReadOnlySpan<T> values,
        Func<int, ReadOnlySpan<T>, bool> predicate) => throw SpecificationOnly();

    /// <summary>Passes the index and two independently sized views to the predicate.</summary>
    public static bool ForAll<TLeft, TRight>(int start, int end, ReadOnlySpan<TLeft> left, ReadOnlySpan<TRight> right,
        Func<int, ReadOnlySpan<TLeft>, ReadOnlySpan<TRight>, bool> predicate) => throw SpecificationOnly();

    /// <summary>True if at least one index in the half-open interval satisfies the predicate.</summary>
    public static bool Exists(int start, int end, Func<int, bool> predicate) => throw SpecificationOnly();

    /// <summary>Tests each index in the interval with a view supplied explicitly.</summary>
    public static bool Exists<T>(int start, int end, ReadOnlySpan<T> values,
        Func<int, ReadOnlySpan<T>, bool> predicate) => throw SpecificationOnly();

    /// <summary>Tests each index in the interval with two independently sized views.</summary>
    public static bool Exists<TLeft, TRight>(int start, int end, ReadOnlySpan<TLeft> left, ReadOnlySpan<TRight> right,
        Func<int, ReadOnlySpan<TLeft>, ReadOnlySpan<TRight>, bool> predicate) => throw SpecificationOnly();

    /// <summary>True if at least one element satisfies the predicate.</summary>
    public static bool Exists<T>(ReadOnlySpan<T> values, Func<T, bool> predicate) => throw SpecificationOnly();

    /// <summary>Tests the zero-based index and element of each position in a view.</summary>
    public static bool Exists<T>(ReadOnlySpan<T> values, Func<int, T, bool> predicate) => throw SpecificationOnly();

    /// <summary>True when every element satisfies the predicate.</summary>
    public static bool ForAll<T>(ReadOnlySpan<T> values, Func<T, bool> predicate) => throw SpecificationOnly();

    /// <summary>Quantifies over the zero-based index and element of a view.</summary>
    public static bool ForAll<T>(ReadOnlySpan<T> values, Func<int, T, bool> predicate) => throw SpecificationOnly();

    /// <summary>Requires equal lengths and relates the elements at every corresponding position.</summary>
    public static bool ForAll<TLeft, TRight>(ReadOnlySpan<TLeft> left, ReadOnlySpan<TRight> right,
        Func<TLeft, TRight, bool> predicate) => throw SpecificationOnly();

    /// <summary>Requires equal lengths and relates the index and both elements at every position.</summary>
    public static bool ForAll<TLeft, TRight>(ReadOnlySpan<TLeft> left, ReadOnlySpan<TRight> right,
        Func<int, TLeft, TRight, bool> predicate) => throw SpecificationOnly();

    /// <summary>Relates every element of the first view to every element of the second, independently of length.</summary>
    public static bool ForAllPairs<TLeft, TRight>(ReadOnlySpan<TLeft> left, ReadOnlySpan<TRight> right,
        Func<TLeft, TRight, bool> predicate) => throw SpecificationOnly();

    /// <summary>Quantifies over the left index and value followed by the right index and value.</summary>
    public static bool ForAllPairs<TLeft, TRight>(ReadOnlySpan<TLeft> left, ReadOnlySpan<TRight> right,
        Func<int, TLeft, int, TRight, bool> predicate) => throw SpecificationOnly();

    private static InvalidOperationException SpecificationOnly() =>
        new("A Zephyr specification was executed. Use specification expressions only in contracts.");
}
