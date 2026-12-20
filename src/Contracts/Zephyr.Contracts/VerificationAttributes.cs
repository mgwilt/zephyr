using System;

namespace Zephyr;

/// <summary>Checks a method against its contracts and the Zephyr safety rules.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class VerifiedAttribute : Attribute;

/// <summary>
/// Makes one verified, pure return expression available to other specifications.
/// The expression and its preconditions are part of the reviewed contract.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class ModelAttribute : Attribute;

/// <summary>Identifies a total Boolean model usable as a named predicate on a value.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class RefinementAttribute : Attribute;

/// <summary>
/// Marks a private, terminating proof procedure. The compiler must erase
/// its calls using Conditional("ZEPHYR_SPECIFICATIONS_ONLY").
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class LemmaAttribute : Attribute;

/// <summary>Requires every loop and recursive call to make progress and the method to return normally.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class TotalAttribute : Attribute;

/// <summary>Forbids managed allocations within the admitted program, including in callees.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class NoAllocAttribute : Attribute;

/// <summary>Requires normal completion of each operation under the declared preconditions.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class NoThrowAttribute : Attribute;

/// <summary>Forbids writes to caller-owned storage.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class PureAttribute : Attribute;

/// <summary>Requests a public, checked forwarding method on a partial static class.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class CheckedEntryPointAttribute : Attribute;

/// <summary>
/// Grants write access to a buffer and requires it to be disjoint from every other
/// buffer argument for the duration of the call. External concurrency is excluded.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter, Inherited = false)]
public sealed class ExclusiveAttribute : Attribute;
