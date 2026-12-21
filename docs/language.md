# Language reference

Zephyr has two source forms. Both bind against the same typed [contract API](../src/Contracts/Zephyr.Contracts/Contract.cs) and use the same verifier.

| `.zcs` | Ordinary `.cs` |
| --- | --- |
| `static verified int F(int x)` | `[Verified] static int F(int x)` |
| `static model bool Allowed(int x)` | `[Verified, Model] static bool Allowed(int x)` |
| `static refinement Tokens(int x)` | `[Verified, Model, Refinement] static bool Tokens(int x)` |
| `Tokens budget` as a parameter | `int budget` and `RequiresRefinement(budget, Tokens(budget));` |
| `private static lemma void Bound(int x)` | `[Verified, Lemma, System.Diagnostics.Conditional("ZEPHYR_SPECIFICATIONS_ONLY")] private static void Bound(int x)` |
| `prove Bound(x);` | `{ Prove(); Bound(x); }` |
| `exclusive scoped Span<int> data` | `[Exclusive] scoped Span<int> data` |
| `move var outgoing = pending;` | `var outgoing = pending; Move(outgoing);` |
| `borrow Span<byte> header = data[..2];` | `Span<byte> header = data[..2]; Borrow(header);` |
| `requires x >= 0;` | `Requires(x >= 0);` |
| `ensures result == x;` | `Ensures(Result<int>() == x);` |
| `depends on (kind, allowed);` | `DependsOn((kind, allowed));` |
| `throws ArgumentOutOfRangeException when x < 0;` | `ThrowsWhen<ArgumentOutOfRangeException>(x < 0);` |
| `ensures on throw (ArgumentException) a[0] == old(a[0]);` | `EnsuresOnThrow<ArgumentException>(a[0] == Old(a[0]));` |
| `modifies data[..count];` | `Modifies(data[..count]);` |
| `borrows data[1..];` | `Borrows(data[1..]);` |
| `decreases remaining;` | `Decreases(remaining);` |
| `invariant i <= count;` | `Invariant(i <= count);` |
| `invariant count <= iteration();` | `Invariant(count <= Iteration());` |
| `assert x < limit;` | `Assert(x < limit);` |
| `refined int n = 0 where n >= 0;` | `int n = 0; Refine(n, n >= 0);` |
| `ghost var saved = data;` | `Ghost(Bind(out var saved, data));` |
| `ghost long used = 0;` | `Ghost(Bind(out long used, 0));` |
| `ghost used = used + cost;` | `Ghost(Bind(out used, used + cost));` |
| `old(data[0])` | `Old(data[0])` |
| `forall(i in 0..n => i >= 0)` | `ForAll(0, n, i => i >= 0)` |
| `exists(x in data => x == key)` | `Exists(data, x => x == key)` |
| `forall(i in 1..n, a = data => a[i] > a[i - 1])` | `ForAll(1, n, data, (i, a) => a[i] > a[i - 1])` |

The examples assume `using System;` for spans, ranges and extension methods. Use `using Zephyr;` for attributes and `using static Zephyr.Contract;` for unqualified marker calls and buffer predicates. In dialect files, method clauses appear between the parameter list and either a block or an expression body. A header clause, `exclusive`, `model`, `lemma` or `verified` opts a method into verification. Semicolons on header clauses are recommended. Use semicolons for statements. Escape identifiers such as `@result` when they would be read as specification keywords.

In C# files, place method clauses at the start of the body. The compiler binds and erases conditional specification calls. The reserved symbol `ZEPHYR_SPECIFICATIONS_ONLY` must remain undefined. Never invoke a logical function such as `Old` as executable code. The [lowering command](build.md) shows which C# declarations the dialect produces.

## What a contract means

* **Requires** limits the input domain. Preconditions are evaluated in order. An earlier requirement can justify a later array access. Zephyr checks that at least one input satisfies the conjunction. A verified caller must establish every requirement before a call.
* **Ensures** must hold on each normal return. Parameters refer to entry values, even if the implementation later reassigns them. A buffer reference denotes the original view with its final contents. `result` denotes a non-void return value of the declared type. Each expression must itself be safe to evaluate.
* **Old** evaluates an expression in the entry state. `old(data)` fixes the entry contents for later slicing and reading. This creates no runtime copy. Nesting `old` or requesting the result in the entry state is invalid.
* **ThrowsWhen** declares an exact exceptional case. Normal exits must exclude its condition. An explicit throw needs a matching exception type and a true declared condition. Different exception types must have disjoint conditions under the preconditions. Several clauses for the same type are alternatives. Throw a new framework exception with zero to two constant string arguments. This includes `nameof` and null string constants. A verified caller must exclude all declared exceptional cases before calling. Catch handlers are outside the subset.
* **Assert** creates an obligation at that program point. A proved assertion may be used in the remaining proof. There is no unchecked assumption statement.

Default checks include integer division, checked overflow, managed array nullability, buffer bounds, write permissions, undeclared exceptions and callee requirements. Plain verification is partial correctness. Use `[Total]` when termination is part of the requirement.

### Effects

| Attribute | Consequence |
| --- | --- |
| `[NoAlloc]` | No modeled managed allocation, including array copies, boxing, exceptions and calls without this guarantee |
| `[NoThrow]` | No modeled exceptional exit inside the verified domain |
| `[Total]` | Normal completion in the model, with termination measures for loops and direct recursion. Calls must target total methods |
| `[Pure]` | No writes to caller-owned storage. Local computation and reads remain allowed |
| `[CheckedEntryPoint]` | Generate a public `NameChecked` forwarding method that checks executable preconditions and exclusive permissions |

Put a checked entry point on a private static verified method with required value parameters inside a top-level partial static class. The wrapper rejects invalid inputs with `ArgumentException`. With `--il`, Zephyr [verifies the public wrapper](verification.md#checked-managed-entry-points) in the compiled DLL. Its checks can allocate and throw outside the kernel's domain. The generator can check `Disjoint` and [selected element predicates](#quantified-guards) without executing a specification marker. Regular callers of an exposed kernel must establish the preconditions themselves.

## Result dependencies

Use `depends on` to name the information that can affect a result. For any two calls satisfying the preconditions, equal values of this expression on entry must imply equal return values. Each execution can use different arguments, read different memory and take a different branch.

```csharp
[Total, Pure, NoAlloc]
static verified byte Color(byte tool, long requestId, bool allowed)
    depends on (allowed, allowed && tool == 1);
    ensures result <= 7;
    ensures (result == 0) == !allowed;
    => !allowed ? (byte)0 : tool == 1 ? (byte)2 : (byte)4;
```

The range permits seven colors for an allowed request. Returning a different color for request 42 can satisfy both `ensures` clauses but violates `depends on`. Denied requests all have the same observation, regardless of tool. The clause does not promise that different observations will produce different colors.

* Use one clause on a `[Total, Pure]` verified method. The observation and the complete result can each be a scalar, flat tuple or supported record. Use a tuple for multiple values. A constant observation requires a constant result throughout the valid domain.
* The observation is a specification expression. It can call models, read a valid element or compute a predicate over a buffer. It cannot depend on `result`, an exit state or an ordinary helper. Zephyr checks its safety after establishing the preconditions. All observation code is erased.
* Callers can use the guarantee without knowing the color mapping. A call with the same observation has the same result, including across the [two executions](verification.md#result-dependencies) used to check a caller.

The guarantee covers the returned value on valid calls. The preconditions themselves can reveal information by restricting the domain. Review them together with any models used in the observation. The proof does not cover timing, memory access patterns, resource exhaustion, rejection by an external guard or what the host chooses to log. Try [AgentTelemetry](../examples/AgentTelemetry) to review a palette change.

## Reusable models

A model is a verified method whose return expression can be used as a definition in other contracts. It is pure, total and allocation-free over its required domain. This [review policy](../examples/AgentRules/Review.zcs) uses one definition in a preview and a generated runtime guard.

```csharp
static model bool Current(int reviewed, int head) => reviewed == head;

static verified int Next(int reviewed, int head)
    requires Current(reviewed, head);
    requires head >= 0 && head < int.MaxValue;
    ensures result > reviewed;
    => head + 1;
```

Use a scalar or [tuple](#multiple-results) return expression, optionally preceded by `requires` clauses. The verifier checks every model call's preconditions, including calls in specifications. A model can read arrays or spans and call other models and supported pure intrinsics. Recursion, writes, arbitrary verified callees and executable uses of ghost expressions are rejected. Model calls inside erased contracts disappear from the caller's IL. Calls from ordinary code and runtime guards execute the same C# definition.

Model definitions are part of the review surface. Editing a shared definition changes the fingerprint of each contract that directly or indirectly uses it. Verification bounds expansion depth at 64 and limits the number of expansions per method with `--max-paths`.

## Named refinements

Use a predicate as a type when the same condition matters to callers, implementations and generated guards. The first parameter supplies the runtime type. Other parameters name bounds supplied at each use.

```csharp
static refinement Tokens(int value) => value >= 0 && value <= 1_000_000;
static refinement Within(int value, int limit) => value >= 0 && value <= limit;

static verified Within<budget> Remaining(Tokens budget, Within<budget> spent)
    ensures result == budget - spent;
{
    Within<budget> left = budget;
    left -= spent;
    return left;
}
```

* **Parameter**. Callers prove `Tokens(budget)` and `Within(spent, budget)`. These requirements appear in parameter order before any explicit `requires`. Changing either `spent` or `budget` rechecks the dependent rule in the body. A generated checked entry point evaluates the predicates before the call.
* **Result**. Every normal exit must prove `Within(result, budget)` with the **entry** value of `budget`. Callers may use this promise without seeing the calculation.
* **Local**. Zephyr applies the [refined local rules](#refined-locals) to `left`. The condition must hold after initialization and each update, including changes to the bound. Loop induction carries live refinements. An invalid update reports `ZPH2019` at the write.

Declare a unique static Boolean predicate with one expression and no preconditions. The inputs may be scalars, flat tuples or [positional records](#positional-records). Use its name for an entire parameter, return type or single initialized local. Bounds are in-scope names or member paths such as `request.Limit` and `queue.Length`. For a calculation, give it a name first or use an explicit clause. Refined types erase to their storage types. Two predicates over `int` cannot distinguish overloads, and an ordinary C# method can pass any `int` to an unguarded method.

The predicate is callable as a [model](#reusable-models). A declaration can follow its uses, live in a partial class or come from a [verified library](build.md#verified-project-references). Use a qualified name such as `ToolBudget.Balance` or import the declaring class with `using static`. An accessible C# type takes precedence over an imported rule. A bind error or an ambiguous import needs qualification. `ZPH1015` identifies a malformed declaration.

[AgentAllowance](../examples/AgentAllowance) uses a result bound `Window<start, queue.Length>` to justify a caller's checked addition. [ShrunkBudget](../examples/Counterexamples/ShrunkBudget.zcs) shows why checking just the initial argument would miss a stale reservation.

## Reusable proofs

A `lemma` establishes a fact about its inputs. It must be a private static `void` method with at least one `ensures` clause. It is implicitly pure, total, allocation-free and nonthrowing. It can use assertions, ghost values, loops and other proofs. Direct recursion must prove strict progress on a nonnegative measure. The [dispatch reservation example](../examples/AgentLemmas) uses induction to prove a sum bound for batches of any length.

```csharp
private static lemma void Split(int budget)
    requires budget >= 0;
    ensures budget / 2 <= budget;
    ensures budget - budget / 2 >= 0;
{ }

static verified int HoldBack(int budget)
    requires budget >= 0;
    ensures result >= 0;
{
    prove Split(budget);
    return budget - budget / 2;
}
```

An empty proof body still requires the solver to establish every guarantee. At `prove Split(budget);` the caller must prove `Split`'s requirements. Only then can it rely on the guarantees for those arguments along that path. If the proof fails, every dependent result is invalidated.

Prefer `prove` for proof calls in dialect files. It requires the selected overload to be a lemma and admits `old(...)` and `iteration()` in arguments. Direct standalone calls work in both source forms with the ordinary `Old(...)` and `Iteration()` spellings. Arguments may include ghost values and initialized snapshots. Overlapping buffers in one invocation must refer to the same symbolic store. Use separate facts or pass scalar elements to compare snapshots of the same region taken at different times.

The program pays no runtime cost for a proof call or its arguments. Managed output may contain the private method definition. Its body receives a source proof and is outside the checked executable surface. Native objects omit it entirely. Private lemmas do not enter the reviewed contract lock. Replacing a reviewed executable method with a lemma removes that contract and fails review.

## Exceptional guarantees

A normal postcondition says nothing about the state a caller observes if the method throws. Use `ensures on throw (Type)` to constrain those writes.

```csharp
static verified void Apply(System.Span<int> queue, int revision, bool approved)
    requires queue.Length > 0;
    modifies queue[..1];
    throws System.InvalidOperationException when !approved;
    ensures on throw (System.InvalidOperationException) queue[0] == old(queue[0]);
    ensures queue[0] == revision;
{
    if (!approved) throw new System.InvalidOperationException("Review required.");
    queue[0] = revision;
}
```

The syntax lowers to `Zephyr.Contract.EnsuresOnThrow<TException>`, following the [.NET contract naming pattern](https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.contracts.contract.ensuresonthrow?view=net-10.0). Each clause needs a `throws` declaration of the same **exact** type. Every clause for that type must hold. Parameter values come from method entry, buffer contents from the exceptional exit, and `old` reads the entry state. There is no `result` on an exceptional exit.

Use an explicit throw statement or a throw expression in a supported conditional or switch expression. The [audit example](../examples/AgentAudit) protects a queue entry and writes a reason before rejection. `ZPH2020` reports a failed guarantee at a throw site. The managed backend checks these paths in emitted CIL. Native kernels cannot allocate or throw a .NET exception.

## Arithmetic and control flow

The verifier uses the bit widths and operand promotions bound by Roslyn. It supports Boolean values, `sbyte`, `byte`, `short`, `ushort`, `char`, `int`, `uint`, `long`, `ulong` and enums. Unchecked arithmetic wraps. `checked` creates representability obligations. `--checked` changes the compilation default. Widen before adding if the contract needs a mathematical sum.

```csharp
[Verified, NoAlloc, Total, Pure]
static uint Midpoint(uint a, uint b)
{
    Ensures((ulong)Result<uint>() == ((ulong)a + b) / 2);
    return (a & b) + ((a ^ b) >> 1);
}
```

Common operations include local bindings, simple assignment, increments, selected compound assignments, short-circuit Boolean logic, comparisons, shifts, bitwise operations, `if`, conditional expressions, switches, integral and relational patterns, `for`, `while`, `break` and `continue`. Supported integral `Math` intrinsics include `Min`, `Max`, `Abs` and `Clamp`. Unsupported overloads and effects are rejected.

### Enums and flags

A [C# enumeration](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/builtin-types/enum) ranges over all bit patterns of its backing integer. `default` can be unnamed. Two named values may be equal. `[Flags]` does not limit the set of possible inputs. A switch over known members still needs a fallback or a proof that other inputs cannot occur. A [checked enum conversion](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/language-specification/conversions#1033-explicit-enumeration-conversions) requires representability in the target storage type. It does not require a declared name.

```csharp
enum Verdict : sbyte { Deny = -1, Allow = 1, Review = 2 }

static verified bool AutoRun(Verdict status)
    ensures result == (status == Verdict.Allow);
    => status switch { Verdict.Allow => true, _ => false };
```

Use declared enums in scalar positions, tuple fields, arrays and spans. [AgentDispatch](../examples/AgentDispatch) demonstrates flags, a signed result, a batch predicate and a generated boundary guard. The [native ABI](native.md#enum-mapping) preserves the storage widths.

## Multiple results

Return a [C# value tuple](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/builtin-types/value-tuples) when a guarantee relates several outputs. The fields can be booleans, integral primitives and enums. Use two to seven fields, with optional names. Nested tuples, reference fields and custom `Deconstruct` methods are outside this subset.

```csharp
static verified (bool Run, int Charge) Decide((bool Approved, int Estimate) call)
    ensures result.Run == (call.Approved && call.Estimate > 0);
    ensures result.Charge == (result.Run ? call.Estimate : 0);
    => call is (true, > 0) ? (true, call.Estimate) : default;
```

Ordinary C# can write `Result<(bool Run, int Charge)>().Charge`. Tuples support value copies, initialized variable field writes, equality, positional and field patterns, conditional and switch expressions, and primitive conversions. A checked narrowing cast must fit every field. In a [deconstruction](https://github.com/dotnet/roslyn/blob/main/docs/features/deconstruction.md), all right-hand values are evaluated before the writes. Targets can be variables, tuple fields on those variables or discards. Swapping `(x, y) = (y, x)` therefore retains both original values.

The [ordered scheduling example](../examples/AgentDecisions) uses an approval model, a tuple passed to a verified helper and a tuple updated on every iteration. The [native calling convention](native.md#tuple-layout) also supports these values. Arguments occupy one slot per element. Returned tuples must fit 16 bytes after alignment.

## Positional records

Use a [readonly record struct](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/builtin-types/record) when field names and the type's identity should travel together. Zephyr keeps that identity across verified calls, even when two records have identical storage. A record may have one to seven positional fields of supported scalar types including enums. Use a single declaration, without attributes, optional parameters, a base list, type parameters or custom members.

```csharp
public readonly record struct Ticket(long Worker, uint Generation, bool Completed);

static refinement Assigned(Ticket ticket) => ticket.Worker != 0;

static verified Assigned Finish(Assigned ticket, long worker, uint generation)
    ensures result.Worker == ticket.Worker;
    ensures result.Generation == ticket.Generation;
    ensures result.Completed == (ticket.Completed ||
        (ticket.Worker == worker && ticket.Generation == generation));
{
    if (ticket.Worker != worker || ticket.Generation != generation)
    {
        return ticket;
    }

    return ticket with { Completed = true };
}
```

Zephyr supports positional construction, named arguments, `default`, object initializers, `with` copies, property reads, equality, typed `Equals`, deconstruction and property or positional patterns. Initializers run in written order. A `with` expression creates a copy, so each assignment still sees the original variable until the entire expression is assigned. A zero-initialized record may violate its refinement. Callers must still prove the predicate.

Use records in model and verified signatures, locals, ghost snapshots and loop invariants. Arrays or spans of records, record classes and user-defined equality are outside this subset. A record imported from a [verified library](build.md#verified-project-references) must occur in an exported contract of that library. The [lease example](../examples/AgentLeases) combines records, refinements, a proof procedure, checked entry points and [native calls](native.md#record-layout).

## Refined locals

A `refined` declaration gives a runtime variable a predicate that follows it through its block. Zephyr proves the predicate at initialization and after each update of any variable it reads. This includes tuple field assignments, parameter updates and changes to ghost values. A deconstruction updates the variables together. A refined variable entering a loop carries its predicate as an additional inductive invariant. Only the ordinary declaration and updates survive compilation.

```csharp
[Total]
static verified int Spend(int attempts, int budget)
    requires attempts >= 0 && budget >= 0;
    ensures result >= 0 && result <= budget;
{
    refined int spent = 0 where spent >= 0 && spent <= budget;
    for (int i = 0; i < attempts; i++)
    {
        if (spent < budget)
        {
            spent++;
        }
    }

    return spent;
}
```

Use a single initialized scalar, flat tuple or positional record. Its predicate must mention the declared variable. It can read live values, entry expressions such as `old(budget)`, models and buffer descriptors such as `data.Length`. Use explicit loop invariants to reason about mutable memory contents. The predicate must be pure and cannot introduce a binding. In ordinary C#, place `Refine` immediately after the declaration in the same block.

A failed refinement (`ZPH2019`) links the invalid initializer or update to its predicate. [Retry quotas](../examples/AgentQuotas) illustrates the difference between a local constraint and the final result required by a reviewed contract. Like an assertion, a local refinement is internal to the implementation and stays outside the contract lock.

## Proof-only locals

Use `ghost` inside a block to explain a calculation without maintaining a second runtime result. Every initializer and update is a checked, pure expression. It can use the same models and logical buffer operations as assertions. Ordinary code cannot read or assign the name. C# may diagnose an attempted read as an unassigned local (`CS0165`). Zephyr rejects executable writes and invalid bindings with `ZPH2018`.

```csharp
static verified int Debit(int initial, int cost)
    requires cost >= 0 && cost <= initial;
    ensures result >= 0;
{
    int remaining = initial;
    ghost var available = remaining;
    remaining -= cost;
    assert remaining == available - cost;
    return remaining;
}
```

Proof variables have ordinary lexical scope. A scalar, tuple or record can be reassigned with `ghost name = expression;`. In a loop supply invariants that relate any proof bookkeeping to the real state. In [Accounting](../examples/AgentProofs/Accounting.zcs), `posted` records an exact ledger sum while the executable maintains only a balance.

A buffer binding freezes its view and initialized contents at the declaration, even when another alias later writes through that view. It is immutable. Use `ghost var saved = data[..written];` for a partially initialized stack buffer. `old(data)` refers to method entry. A ghost can capture this expression, but `old(saved)` would refer to a local that did not exist at entry.

## Loop contracts

Place invariants and a decreasing measure before the first executable statement of a loop body. They describe the state **before the condition test**, including the final test that exits the loop.

```csharp
[Total]
static verified int Count(int end)
    requires end >= 0;
    ensures result == end;
{
    int i = 0;
    while (i < end)
    {
        invariant i >= 0 && i <= end;
        decreases end - i;
        i++;
    }
    return i;
}
```

The checker proves initialization and preservation across the body, `continue` paths and the `for` increment. An explicit measure must remain nonnegative and decrease strictly on every back edge. A canonical `for (int i = start; i < limit; i++)` with a nonnegative constant `start` can infer a counter invariant and remaining-distance measure. Its initial state permits `start > limit`, so the loop can execute zero times. The inferred facts still require proof. A directly recursive method needs a method-level measure. Mutually recursive groups are rejected.

For a canonical counted loop starting at zero with no written invariant and one statement, Zephyr can also infer content properties used in the postconditions. The [copy](../examples/Buffers/Copy.zcs) and [fill](../examples/Buffers/Redaction.zcs) examples establish what was written to the prefix and what stayed unchanged in the suffix. The [first-match search](../examples/Buffers/Lookup.cs) establishes that every earlier element failed the comparison. These facts refer to the state just before the loop. Earlier mutations still have to satisfy any method-entry guarantee. The JSON report records both proof phases under `ZPH2009`. For other traversal patterns, write the invariants at the start of the body.

### Counting down

The [counter recognizer](../src/Compilers/Verification/Zephyr.Verification/MethodVerifier.Counters.cs) captures the initial value of a local `int` once. It supports `--i`, `i--`, `i -= 1` and `i = i - 1`. It checks the lower and upper bounds at entry and on every back edge, including `continue`. Negative starts can skip the loop. An explicit `decreases` clause takes precedence.

| Header | Element just visited in the body | Remaining iterations at a running loop head |
| --- | --- | --- |
| `for (int i = count - 1; i >= 0; --i)` | `items[i]` | `i + 1` |
| `for (int i = count; i > 0; i--)` | `items[i - 1]` | `i` |

The equivalent tests `i > -1` and `i >= 1` work too. An inclusive countdown can start at `int.MaxValue`, so the proof uses an unsigned 32-bit distance. Source expressions still use their own checked or unchecked arithmetic. Zephyr checks the distance after the actual body and increment. An assignment that restores the old counter can fail `ZPH2010`.

A single store can suggest a uniform or copied suffix and the initialized region of a stack buffer. A search with an early return can suggest that no later element matched. In the [outbox](../examples/AgentOutbox/Policy/Pending.zcs), the verifier also checks that a backwards move preserves all unread source cells, even when source and destination overlap. These are proposed invariants. The verifier still proves their base case and induction step. Provide an explicit invariant when a different traversal requires one.

### Iterating over arrays and spans

Use a by-value `foreach` over an integral array, `Span<T>` or `ReadOnlySpan<T>`, with `var` or the declared element type. The verifier captures the collection once, checks array presence and proves index bounds, initialization and termination. Each iteration reads the current store. An assignment through an alias can affect a later element.

The specification expression `iteration()` gives the number of completed iterations of the nearest enclosing `foreach`. At the loop head it can equal the length. The current element is available only inside the body, including `assert`. See the [event collector](../examples/AgentEvents/Framing.zcs) for a quantified prefix and an early return with an inferred invariant.

```csharp
[Total, Pure, NoAlloc]
static verified int CountFailures(System.ReadOnlySpan<int> codes)
    ensures result >= 0 && result <= codes.Length;
{
    int failures = 0;
    foreach (int code in codes)
    {
        invariant failures >= 0 && failures <= iteration();
        assert code == codes[iteration()];
        if (code != 0) failures++;
    }
    return failures;
}
```

### Sums and counts

Use `CountOf(view, value)` for the exact number of occurrences as an `int`. Use `Sum(view)` for the signed `long` mathematical total of integral elements up to 32 bits wide. A .NET view contains at most `int.MaxValue` elements, so every such sum fits. The accumulator in executable C# still needs a suitable type. A checked addition in a narrow variable can fail before it widens.

Both operations are erased. They work in assertions, invariants and postconditions. Use `old(data)` to refer to the initial contents. The [ledger](../examples/AgentAccounting/Ledger.zcs) shows two ways to prove a sum. `Usage` states just the postcondition and lets the verifier infer the completed prefix. `Net` writes out the invariant. The [event collector](../examples/AgentEvents/Framing.zcs) proves the exact newline count as well as a separate property relating zero to the absence of a newline.

```csharp
[Total, Pure, NoAlloc]
static verified int CountFailures(System.ReadOnlySpan<byte> status, byte failed)
    ensures result == CountOf(status, failed);
{
    int count = 0;
    foreach (byte code in status)
    {
        if (code == failed) count++;
    }
    return count;
}
```

For inference use `result == Sum(data)` or `result == CountOf(data, key)` over a direct input or [a slice](../examples/AgentHandoff/Envelope.zcs) and one statement updating a single accumulator. For a loop with other state, supply the prefix equation yourself.

## Quantified expressions

Use `forall` to require a predicate at every position and `exists` to require at least one match. An empty domain satisfies `forall` and fails `exists`. The kernel contains neither the lambda nor its arguments after erasure. For a [checked boundary](#quantified-guards), Zephyr can generate a separate runtime test for some of these predicates.

```csharp
[Total, Pure, NoAlloc]
static verified bool Contains(ReadOnlySpan<int> ids, int target)
    ensures result == exists(id in ids => id == target);
{
    for (int i = 0; i < ids.Length; i++)
    {
        invariant forall(id in ids[..i] => id != target);
        if (ids[i] == target) return true;
    }

    return false;
}
```

An element binder takes one value from the supplied view. A range binder takes a signed `int` in the half-open interval `start..end`. Both bounds are required. If `end <= start`, the interval is empty. A negative lower bound is valid, and every executed subscript must still be in bounds.

To compare neighboring elements or read multiple views, pass one or two aliases after a range. In `forall(i in 0..n, a = output, b = old(input) => a[offset + i] == b[i])`, `a` and `b` name the complete views. Their lengths can differ. The verifier checks each subscript and initialization under the range and any short-circuit conditions. The ordinary C# form is `ForAll(0, n, output, Old(input), (i, a, b) => a[offset + i] == b[i])`. The lambda receives the spans as parameters, so it never captures a byref-like local. `Exists` has the same range overloads.

See [receipt reconciliation](../examples/AgentReplay) for a strict-order check starting at 1, a longest common prefix and a search that must return the **first** matching request. When a direct `forall` or `!exists` fails, look for `$index` in the counterexample. A range can refer to several positions at once, so only element binders attach a specific `$value`.

## Buffers and aliasing

Use one-dimensional arrays or `Span<T>` and `ReadOnlySpan<T>` of integral elements. A C# non-nullable annotation alone supplies no proof of array presence. Use `requires data != null;` before reading its length. Bounds use zero-based half-open intervals. `data[^1]` is the last element. `data[^0]` is outside the buffer. A span range creates another view, while an array range creates a copy.

* Array equality tests reference identity. Distinct managed arrays have disjoint elements. Two empty arrays can be disjoint and still reference the same object. Use `Disjoint` for views since slices can partially overlap.
* `modifies data[a..b];` permits writes inside that entry range on a span. Unlisted storage stays outside the write set. Local fresh arrays have their own write permission. A callee may modify its whole declared region, so prove a stronger postcondition if a caller needs to know which bytes actually change.
* `borrows data[a..b];` specifies the exact region a span-valued method returns. The verifier checks offset and length, even for slices with identical contents. Use exactly one clause over an input span or view. A borrowed return may narrow a writable span to a read-only one. The returning method has no write permission. The returned view shares the caller's existing storage and permissions. Roslyn still enforces reference lifetimes.
* `exclusive Span<byte> output` permits writes to the whole output and requires it to be disjoint from every other buffer argument. Empty slices are disjoint. The current exclusive rule requires a common element type. It governs the duration of this call. External aliases and concurrent writers remain the host's responsibility.
* `Disjoint(a, b)` expresses separation without granting writes. `ReadOnlySpan<T>` forbids writes through that view but a writable alias can still change its contents.
* `PrefixEquals(destination, old(source))` checks the length and corresponding elements. `AllEqual(data[..n], value)` is a uniform-value predicate. `UnchangedFrom(data, n)` compares the suffix to the entry store.
* `ForAll(start, end, i => predicate)` quantifies over signed `int` indices in `[start, end)`. An empty range satisfies it.
* `ForAll(data, value => value >= 0)` and `ForAll(data, (i, value) => value == i)` pass scalar elements to the lambda. Indices start at zero relative to the supplied view. The lambda never captures a span. See [first delimiter](../examples/NativeBuffers/Scanner.zcs).
* `ForAllPairs(left, right, (x, y) => x != y)` compares **every** left element with **every** right element. The indexed form takes `(i, x, j, y)`, using separate zero-based indices relative to the two views. Lengths can differ. An empty view on either side makes the predicate true. [Batch permissions](../examples/AgentPermissions) shows nested loops and a duplicate search over one view. A counterexample to a directly quantified guarantee can report both positions and their values.
* `ForAll(old(data), data, (before, after) => after >= before)` requires equal lengths and evaluates the predicate at corresponding positions. The indexed form takes `(i, before, after)`. Either view can be a slice. For a direct destination in a counted loop, Zephyr can infer the paired property over the completed prefix and preservation of the unvisited suffix. The [transcript filter](../examples/NativeBuffers/Transcript.zcs) uses this rule.

Use expression lambdas. These logical expressions appear only in erased specifications. A violated universal property can report `$index` and `$value` or `$left` and `$right` even when the failing element lies beyond the input preview. A failure of length equality alone has no violating element.

See the [buffer examples](../examples/Buffers) for copy, redaction, search, ranges and ownership. [TranscriptFrame](../examples/Buffers/TranscriptFrame.zcs) lends a payload view, updates one byte through it and clears only the payload in a loop. The [verification model](verification.md) describes unsupported constructs and trust assumptions.

### Array views

The [`Span<T>`](https://learn.microsoft.com/en-us/dotnet/api/system.span-1.-ctor?view=net-10.0) and [`ReadOnlySpan<T>`](https://learn.microsoft.com/en-us/dotnet/api/system.readonlyspan-1.-ctor?view=net-10.0) constructors accept an array or an array with a start and length. `new Span<int>(values, index, 1)` gives a writable view of one existing cell. Zephyr checks both bounds. A null array can yield only an empty view at offset zero.

Use [`MemoryExtensions.AsSpan`](https://learn.microsoft.com/en-us/dotnet/api/system.memoryextensions.asspan?view=net-10.0) to lend part of an array to a span operation. The managed verifier recognizes `data.AsSpan()`, `data.AsSpan(start)`, `data.AsSpan(start, count)`, an `Index` such as `^4` and a `Range` such as `1..^1`. Each form keeps the original storage and its write permissions. [AgentContext](../examples/AgentContext) uses these views to move overlapping messages in place.

```csharp
[Total, NoAlloc]
static verified void ClearBody(byte[] data)
    requires data != null && data.Length >= 2;
    modifies data.AsSpan(1..^1);
    ensures AllEqual(data.AsSpan(1..^1), (byte)0);
{
    Range body = 1..^1;
    data.AsSpan(body).Clear();
}
```

An `Index` distance must be nonnegative even when the index is never used. The checker resolves each endpoint against the view's own length. The two endpoints may coincide. It checks `start <= end` and `end <= Length` before granting access. Locals can use the framework constructors, `Index.Start`, `Index.End`, `Index.FromStart`, `Index.FromEnd`, `Range.All`, `Range.StartAt` and `Range.EndAt`. Read the components with `Value` and `IsFromEnd` or `Start` and `End`. `Index.GetOffset` computes an offset without proving it is in bounds. `Range.GetOffsetAndLength` checks the resolved range.

A null array and an empty array differ. These calls on a null array produce an empty span.

* `AsSpan()`, `AsSpan(0)` and `AsSpan(0, 0)`
* `AsSpan(Index.Start)`, `AsSpan(0..0)` and `AsSpan(..0)`

On a null array, `AsSpan(^0)` and `AsSpan(..)` can throw. The [runtime checks the original endpoints](https://github.com/dotnet/runtime/blob/v10.0.15/src/libraries/System.Private.CoreLib/src/System/MemoryExtensions.cs#L24-L80) before resolving their offsets. Use `requires data != null;` to rule this out. Native exports take spans instead of managed arrays.

### List and slice patterns

Use [C# list patterns](https://learn.microsoft.com/en-us/dotnet/csharp/fundamentals/patterns/list-patterns) in `is` expressions, `switch` statements, switch expressions and contracts over supported arrays and spans. Constants, relational and logical patterns, discards, variable captures, a single slice and nested list patterns can be combined. A `when` guard runs only on a match. A false guard lets a later case handle the same input.

```csharp
[Total, Pure, NoAlloc]
static verified bool IsProposal(ReadOnlySpan<byte> request)
    ensures result == (request.Length >= 5 && request[0] == 1 &&
        request[1] == 2 && request[2] == request.Length - 4 && request[^1] == 10);
    => request is [1, 2, > 0 and var size, .. var body, 10] && body.Length == size;
```

* `[]` matches an empty input. `[..]` matches any length. Neither matches a null array.
* Without `..` the length must be exact. With `..` it must cover the prefix and suffix. For example, `[1, .. var body, 10]` matches `[1, 10]`, so check `body.Length` before reading `body[0]`.
* `..` and `.. _` can skip any number of elements without copying. A discarded element (`_`) still counts toward the required length.
* On a span, `.. var body` is a slice with the same storage and permissions. On an array, the same syntax copies elements. The array capture is rejected under `[NoAlloc]` and in specifications. Use `data.AsSpan()` for a view.
* A stack buffer needs initialized data at every position the compiler may inspect after the shape check. The [pattern rules](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/language-specification/patterns) allow reordering. A mismatching prefix alone cannot protect a later read.

[AgentFrames](../examples/AgentFrames) uses both kinds of capture. Its span parser can run as a native export. Its managed preview masks a private copy.

### Fresh arrays

For a local `new int[count]`, Zephyr proves `0 <= count && count <= Array.MaxLength`, models the initial zeros and gives the method permission to write the new elements. The same rule works for the other supported integral element types. [Array.MaxLength](https://learn.microsoft.com/en-us/dotnet/api/system.array.maxlength?view=net-10.0) is an upper bound on element count. Sufficient storage and the runtime's ability to allocate the requested array remain assumptions.

```csharp
[Total, Pure]
static verified int LastAfterFirstWrite(int count, int first)
    requires count > 0 && count <= Array.MaxLength;
    ensures result == (count == 1 ? first : 0);
{
    int[] work = new int[count];
    work[0] = first;
    return work[^1];
}
```

An array range such as `items[1..^1]` starts with the selected values. It can be modified independently of `items`. Use `items.AsSpan(1..^1)` for a writable alias. The runtime may share a zero-length range with another empty array, so avoid relying on the reference identity of an empty slice. Local arrays and array copies are managed operations. Use spans for native code.

### Initializers and collection expressions

An array initializer can mix constants and computed values. For example, `byte[] read = { 1, 1, id, 10 };` builds a request with a caller-provided object ID. Zephyr follows the bound conversions, evaluation order and writes for explicit and inferred element types. The [tests](../tests/Zephyr.Tests/ArrayInitializerTests.cs) cover the supported integer widths and enum tables.

A [collection expression](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/operators/collection-expressions) can spread arrays and spans of the same element type into a one-dimensional array. This version of the [proposal writer](../examples/AgentFrames/Managed/Outgoing.zcs) requires the caller to check the body length and output capacity.

```csharp
[Total]
static verified int WriteProposal(ReadOnlySpan<byte> body, Span<byte> output)
    requires body.Length > 0 && body.Length <= byte.MaxValue;
    requires output.Length >= body.Length + 4;
    modifies output;
    ensures result == body.Length + 4;
    ensures output[0] == 1 && output[1] == 2 && output[2] == body.Length && output[result - 1] == 10;
    ensures PrefixEquals(output[3..], old(body)) && UnchangedFrom(output, result);
{
    ReadOnlySpan<byte> header = [1, 2, (byte)body.Length];
    byte[] request = [..header, ..body, 10];
    request.AsSpan().CopyTo(output);
    return request.Length;
}
```

Zephyr checks presence, initialization and read access for every spread. It sums the expanded lengths in 64 bits and requires the total to fit `Array.MaxLength` before using a 32-bit offset. The request has captured the body by the time `CopyTo` starts. That matters when `output` overlaps `body`.

`int[] copy = [..values];` and `values.ToArray()` both copy elements when `values` is an integral array or span. For [`Enumerable.ToArray`](https://learn.microsoft.com/en-us/dotnet/api/system.linq.enumerable.toarray?view=net-10.0), supply an actual array. Custom enumerators and collection builders are outside this subset. Some arrangements of elements and spreads cause Roslyn to emit a temporary list. Run with `--il` to check the exact lowering.

`[NoAlloc]` rules out array creation, array collection expressions including `[]`, and these copies. Zephyr models `Array.Empty<T>()` as the .NET runtime's cached array for `T`. Initialization of runtime caches is outside the allocation model. Empty collection expressions may share an identity. Explicit `new T[0]` allocations are fresh.

### Fixed span literals

Use `Span<T>` for writable local storage and `ReadOnlySpan<T>` for lookup tables. Empty and fixed-size literals with supported integral or enum elements are compatible with `[NoAlloc]`. Initialize a nonempty fixed span outside loops. Pass it directly to a verified method or keep a local view. A slice aliases the same elements.

```csharp
[Total, Pure, NoAlloc]
static verified byte Cost(byte tool, byte publish)
    ensures result == (tool == 1 ? 2 : tool == 2 ? publish : 0);
{
    ReadOnlySpan<byte> defaults = [0, 2];
    Span<byte> costs = [defaults[0], defaults[1], publish];
    return tool < costs.Length ? costs[tool] : (byte)0;
}
```

Two read-only constant tables may share storage. Zephyr can prove facts about their values without assuming `Disjoint`. A literal also cannot satisfy a promise to return a borrowed region of an input. A spread such as `Span<int> snapshot = [..values];` creates a copy and requires permission to allocate.

Review the [dispatcher patch](../examples/AgentDispatch/README.md#replace-branches-with-a-lookup-table) to see what happens when an agent changes a permission table. The [managed checker](verification.md#fixed-span-storage) verifies the generated storage and helpers. [Native exports](native.md#constant-tables) also support nonempty constant `ReadOnlySpan<T>` tables embedded in compiler data.

### UTF-8 literals

The C# `u8` suffix produces a `ReadOnlySpan<byte>`. Use it in code and contracts for protocol bytes and fixed text. Put executable literal initializers outside loops. A literal and a concatenation of literals both work with `[NoAlloc]`.

```csharp
[Total, Pure, NoAlloc]
static verified int MessageLength()
    ensures result == 10;
{
    ReadOnlySpan<byte> marker = "RE"u8 + "VIEW\n"u8;
    assert marker.Length == 7 && marker[^1] == 10;
    ReadOnlySpan<byte> word = "é\0"u8;
    assert word.Length == 3 && word[0] == 0xC3 && word[1] == 0xA9 && word[2] == 0;
    return marker.Length + word.Length;
}
```

Zephyr encodes the [text bound by Roslyn](https://learn.microsoft.com/en-us/dotnet/api/microsoft.codeanalysis.operations.iutf8stringoperation) and compares the program's behavior with the compiled data. C# puts [one zero beyond the literal](https://github.com/dotnet/csharplang/blob/main/proposals/csharp-11.0/utf8-string-literals.md). The explicit `\0` is part of `word`. Reading `word[3]` fails the bounds proof. Slices and offsets count bytes. The contract must specify any requirements about character boundaries.

In [AgentStream](../examples/AgentStream/ToolOutput.zcs), `AppendReview` uses `TryCopyTo` on a UTF-8 marker. The postcondition spells out the expected bytes so that changing the marker alone fails verification. The same code runs in managed and [native](native.md#constant-tables) kernels.

### Span comparisons

The comparer-free [`SequenceEqual`](https://learn.microsoft.com/en-us/dotnet/api/system.memoryextensions.sequenceequal?view=net-10.0), [`StartsWith`](https://learn.microsoft.com/en-us/dotnet/api/system.memoryextensions.startswith?view=net-10.0) and [`EndsWith`](https://learn.microsoft.com/en-us/dotnet/api/system.memoryextensions.endswith?view=net-10.0) methods work in code, contracts and checked entry guards. Use `Span<T>` or `ReadOnlySpan<T>` of the same built-in signed or unsigned integer type or `char`. Supply a read-only pattern, or a single element for the prefix and suffix tests.

```csharp
[Total, Pure, NoAlloc]
static verified bool IsRead(ReadOnlySpan<byte> name)
    ensures result == name.SequenceEqual("read"u8);
    => name.Length == 4 && name.StartsWith("read"u8);
```

* Equality requires identical lengths. An empty pattern matches the beginning and end of every span but equals only another empty span. A single element never matches an empty span.
* A failed length test reads no elements. When a comparison can proceed, the whole window and the pattern must be initialized and readable, even if their first elements differ. The two views can overlap.
* Comparison uses element values. There is no decoding, Unicode normalization, case folding or implicit truncation at zero. A `char` is a UTF-16 code unit. The verifier declines custom comparers and `StringComparison` overloads.
* `PrefixEquals` stays available as an erased predicate, including for `old(source)`. Use `StartsWith` when the test must run.

[AgentCommands](../examples/AgentCommands) shows why a prefix alone cannot identify a tool and how to compare a complete reviewed proposal with its pending version. See [native comparisons](native.md#span-comparisons) for machine-code checks.

### Span searches

Use `System.MemoryExtensions` on `Span<T>` and `ReadOnlySpan<T>` with a built-in integral element type or `char`. The following scalar overloads work in implementations, contracts, models and checked guards.

| Desired result | One scalar key | Two or three scalar keys |
| --- | --- | --- |
| First matching index | [`IndexOf`](https://learn.microsoft.com/en-us/dotnet/api/system.memoryextensions.indexof?view=net-10.0) | [`IndexOfAny`](https://learn.microsoft.com/en-us/dotnet/api/system.memoryextensions.indexofany?view=net-10.0) |
| Last matching index | [`LastIndexOf`](https://learn.microsoft.com/en-us/dotnet/api/system.memoryextensions.lastindexof?view=net-10.0) | [`LastIndexOfAny`](https://learn.microsoft.com/en-us/dotnet/api/system.memoryextensions.lastindexofany?view=net-10.0) |
| Any match | [`Contains`](https://learn.microsoft.com/en-us/dotnet/api/system.memoryextensions.contains?view=net-10.0) | [`ContainsAny`](https://learn.microsoft.com/en-us/dotnet/api/system.memoryextensions.containsany?view=net-10.0) |

| Matching rule | First | Last | Any |
| --- | --- | --- | --- |
| Differs from every supplied key (one to three) | `IndexOfAnyExcept` | `LastIndexOfAnyExcept` | `ContainsAnyExcept` |
| Inside an inclusive interval | `IndexOfAnyInRange` | `LastIndexOfAnyInRange` | `ContainsAnyInRange` |
| Outside an inclusive interval | `IndexOfAnyExceptInRange` | `LastIndexOfAnyExceptInRange` | `ContainsAnyExceptInRange` |

Use two endpoints of the element type for an interval. Both endpoints match, even if they are equal. On a nonempty view Zephyr must prove `low <= high`. An explicit check on the path or a precondition can establish the order. The [status lookup](../examples/NativeBuffers/Records.zcs) instead uses the existence of a match. See [why a reversed interval can produce `ZPH2022`](verification.md#span-searches).

The index counts elements from the start of the supplied view. A miss, including an empty input, gives −1 or `false`. Repeated keys have no effect. A `char` search sees UTF-16 code units. A byte search sees individual bytes, including embedded zeros.

```csharp
[Total, Pure, NoAlloc]
static verified int NextRecord(ReadOnlySpan<byte> data)
    requires data.Contains((byte)'\n');
    ensures result > 0 && result <= data.Length;
    ensures data[result - 1] == '\n';
    ensures ForAll(data, (i, b) => i >= result - 1 || b != '\n');
    => data.IndexOf((byte)'\n') + 1;
```

The last clause rules out skipping an earlier newline. The precondition rules out a missing one. When absence is legal, test the returned index before indexing or slicing. To retain an incomplete suffix, search from the other end as in [AgentInbox](../examples/AgentInbox).

The whole view must be readable and initialized. A known first match does not permit exposing uninitialized stack cells or a region under an active writer. `old(data.IndexOf(key))` searches the entry snapshot. Overloads taking a subsequence, a collection of candidates, `SearchValues<T>`, a comparer or a `StringComparison` remain outside this model. See [search semantics](verification.md#span-searches) and [native validation](native.md#span-searches).

### Quantified guards

A [checked entry point](verification.md#checked-managed-entry-points) and a [managed binding for native code](native.md#calling-a-kernel-from-net) can enforce these preconditions on a span of integral elements or `char`.

| Requirement | Runtime check |
| --- | --- |
| `AllEqual(data, key)` | No element differs from `key` |
| `forall(x in data => x == 1 || x == 2)` | No element falls outside the set |
| `exists(x in data => x != 0 && x != 255)` | At least one element falls outside the set |
| `forall(x in data => lo <= x && x <= hi)` | No element falls outside the closed interval |
| `exists(x in data => x < lo || x > hi)` | At least one element falls outside the closed interval |

Both `forall` and `exists` work with each form, as do the equivalent `ForAll` and `Exists` marker calls. Use one element parameter, one to three equalities joined by `||` or inequalities joined by `&&`, or the paired interval comparisons shown above. A key or endpoint can be a representable integral constant or a parameter of the element type. The condition can put the element on either side of a comparison. A reversed mathematical interval is empty, so the generated guard handles it before executing a range search.

More general quantified requirements remain available in proofs. A checked boundary with an unsupported predicate, such as one using the index, fails generation with `ZPH0005` for a public C# wrapper or `ZPH5004` for a native binding. For a more complex rule use a separately verified validator in front of the private helper, as in [AgentPlan](../examples/AgentPlan).

### Moves and scoped borrows

The [envelope example](../examples/AgentHandoff/Envelope.zcs) transfers a work buffer, lends the header to a writer and shares the payload with a reader. At the end of the block, the owner can read the header again.

```csharp
static verified byte Stamp(exclusive System.Span<byte> work)
    requires work.Length >= 2;
    ensures result == old(work[1]);
{
    move var packet = work;
    {
        borrow var header = packet[..1];
        borrow System.ReadOnlySpan<byte> payload = packet[1..];
        header[0] = payload[0];
    }
    return packet[0];
}
```

* `move` initializes one local from an array or span variable of the same type. Every other live buffer binding must be disjoint. The old name becomes unavailable for executable reads until assigned another value. Entry contracts can still refer to the original arguments. Move an outer variable before entering a loop. [Stale use](../examples/Counterexamples/MovedWork.zcs) produces `ZPH2016`.
* `borrow` binds a span local until the end of its enclosing block. A `Span<T>` needs existing write permission and excludes other access to its region. A `ReadOnlySpan<T>` allows other readers. The checker proves separation of actual cells, slices, bulk copies and call arguments. It permits disjoint updates and rejects [a conflicting write](../examples/Counterexamples/LoanConflict.zcs) with `ZPH2017`.
* Pass a borrowed view directly to a verified call or use it in place. Reassigning the local, saving a derived view in another variable and returning the loan are disallowed. To return a span, end the scope and use a `borrows` clause on the method.

The syntax requires one initialized local in a block. In ordinary C# put `Move(local);` or `Borrow(local);` immediately after its declaration. The markers disappear during compilation. These rules govern source access within the verified method. A move copies a descriptor at runtime. It cannot invalidate aliases outside the method, erase bytes, guarantee synchronization or constrain the behavior of an ordinary C# caller.

### Bulk operations

The [transcript queue](../examples/Buffers/TranscriptQueue.zcs) compacts overlapping records, clears stale bytes and redacts a slice. Zephyr checks the actual written region against `modifies`, including the following operations.

* `data.Clear()` writes the default value. `data.Fill(value)` writes the supplied scalar throughout the view.
* [CopyTo](https://learn.microsoft.com/en-us/dotnet/api/system.span-1.copyto?view=net-10.0) requires enough space. The copied prefix equals the original source, even if the destination starts inside it. The suffix keeps its previous contents.
* [TryCopyTo](https://learn.microsoft.com/en-us/dotnet/api/system.readonlyspan-1.trycopyto?view=net-10.0) returns `false` without writing anything when the destination is short. Otherwise it has the same effect as `CopyTo`. Use it directly in an `if`, local declaration, assignment to a variable, return or standalone statement. Keep mutations out of conditional subexpressions and specifications.

These operations work on [native spans](native.md#overlapping-span-operations) as well. See the [resumable output stream](../examples/AgentStream) for overlapping views, both directions of traversal and a short-buffer fallback. The [owner table](../examples/NativeBuffers/Records.zcs) moves 64-bit values within one span using element offsets.

### Binary fields

Use [`System.Buffers.Binary.BinaryPrimitives`](https://learn.microsoft.com/en-us/dotnet/api/system.buffers.binary.binaryprimitives?view=net-10.0) to encode or decode signed and unsigned 16-, 32- and 64-bit integers in either byte order. The [agent patch example](../examples/AgentEnvelope) checks a length, a revision and a request ID at different offsets.

```csharp
[Total, NoAlloc]
static verified bool TryPut(System.Span<byte> bytes, uint revision)
    modifies bytes[..System.Math.Min(4, bytes.Length)];
    ensures result == (bytes.Length >= 4);
    ensures !result || System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes) == revision;
    ensures UnchangedFrom(bytes, result ? 4 : 0);
    => System.Buffers.Binary.BinaryPrimitives.TryWriteUInt32LittleEndian(bytes, revision);
```

* `Read` and `Write` require enough space in the supplied view. A slice changes the starting byte and the available length. Zephyr checks the exact field against scoped borrows, stack initialization and write permissions.
* `TryWrite` returns false and writes nothing on a short destination. `TryRead` returns false and assigns zero to the output on a short source. Use `out var field`, an ordinary integer local or a discard. Updating an existing local must preserve its refinements.
* Only reads without an output argument and scalar `ReverseEndianness` calls can appear in specifications. Byte reversal also supports `byte` and `sbyte` as identity operations. Keep operations with outputs in a separate statement, local initializer, assignment, return or `if` condition. A short-circuited subexpression cannot perform the write.

Floating-point, platform-sized, 128-bit and bulk reversal overloads are outside this model.

### Stack storage

Use a local declaration such as `Span<byte> scratch = stackalloc byte[size];` outside a loop. [C# stack allocation](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/operators/stackalloc) is compatible with `NoAlloc`. The count must be nonnegative and the byte extent must fit a signed 32-bit integer. The developer remains responsible for keeping allocations within the available stack. The [agent journal](../examples/AgentJournal/Journal.zcs) limits its payload to 512 bytes before allocating two extra bytes for metadata.

An uninitialized span starts with **no readable cells**. An initializer, indexed store, `Clear`, `Fill` or successful copy establishes initialized cells. Slices share that information. A counted loop that assigns `scratch[i]` in its single statement can establish an initialized prefix or suffix by induction, depending on traversal direction. A compound assignment or increment needs the old value. Calls to other verified methods require the entire view passed to them to be initialized. Pass only a filled slice when a scratch suffix remains unused.

For a [native export](native.md#fixed-local-buffers), use a small, positive constant count. [TrySchedule](../examples/AgentBatch/Policy/Dispatch.zcs) evaluates four reads into a local span before it touches an overlapping output. [Preview](../examples/Native/WorkQueue.zcs) initializes eight integers in a loop and reads the entry that would occupy a requested position after a swap.

The [missing status byte](../examples/Counterexamples/UninitializedRecord.zcs) fails with `ZPH2015`. Its witness gives the uninitialized index relative to the view being read or copied.
