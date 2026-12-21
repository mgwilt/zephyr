# Zephyr

> [!NOTE]
> Zephyr is a **giga slop experiment** exploring what C# could do if coding agents had to prove their changes preserved a developer’s contracts. The experiment has wrapped up. Treat this as a research prototype.

Zephyr extends C# with contracts for code a developer or coding agent can change under review. A verified method must honor its contract. A verified caller must prove the conditions for calling it. Zephyr checks arithmetic, buffer accesses and effects, reports failing inputs, and can reject a patch that edits the specification to make itself pass.

This monorepo contains a Roslyn-based compiler, a verifier, build integration, agent tools and Arm64 and x64 backends. Verification applies to selected methods within the [supported language and execution model](docs/verification.md). The rest of an application remains ordinary .NET code.

[Zephyr checks its own compiler](docs/self-verification.md). The build verifies production code in the front end, native emitter, decoder, proof search and certificate checker against reviewed contracts and the actual compiled assemblies. Try [reviewing changes to the Arm64 encoder and the proof checker](examples/AgentCompiler/README.md).

```csharp
using Zephyr;

public static partial class Budget
{
    public static refinement Tokens(int value) => value >= 0;
    public static refinement Within(int value, int limit) => value >= 0 && value <= limit;

    [Total, NoAlloc, Pure, CheckedEntryPoint]
    private static verified Within<requested> Grant(Tokens budget, Within<budget> spent, Tokens requested)
        ensures result <= budget - spent;
        ensures result == System.Math.Min(requested, budget - spent);
        => System.Math.Min(requested, budget - spent);
}
```

Save this as `Budget.zcs`. The [refinement](docs/language.md#named-refinements) `Within<budget>` means that `spent` is an integer between zero and the current budget. Zephyr checks every verified caller and proves the result is within the requested amount. For ordinary C# callers the compiler generates `Budget.GrantChecked(int, int, int)`. An invalid request throws `ArgumentException` at this boundary. The private kernel has no runtime specification checks.

## Try it

Use the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) with feature band 10.0.300 or later in the same major version. The bundled solver supports macOS and glibc Linux on x64 and Arm64, and Windows on x64 and x86. The initial restore needs NuGet access.

```sh
./build.sh
./zephyr verify examples/AgentPolicies --all --il -v
./zephyr verify examples/AgentReplay --all --il --checked --lock examples/AgentReplay/contracts.lock.json
./zephyr verify examples/AgentStream --all --target linux-x64 --checked --lock examples/AgentStream/contracts.lock.json
./zephyr verify examples/Buffers --all --il
dotnet run --project examples/AgentHost -c Release --no-build
dotnet run --project examples/AgentAllowance -c Release --no-build
dotnet run --project examples/AgentCertificates -c Release --no-build
dotnet run --project examples/AgentCommands -c Release --no-build
dotnet run --project examples/AgentInbox -c Release --no-build
dotnet run --project examples/AgentPlan -c Release --no-build
dotnet run --project examples/AgentTelemetry -c Release --no-build
dotnet run --project examples/AgentContext -c Release --no-build
dotnet run --project examples/AgentDecisions -c Release --no-build
dotnet run --project examples/AgentDispatch -c Release --no-build
dotnet run --project examples/AgentEnvelope -c Release --no-build
dotnet run --project examples/AgentFrames -c Release --no-build
dotnet run --project examples/AgentLeases -c Release --no-build
dotnet run --project examples/AgentClient -c Release --no-build
```

Use `build.cmd` on Windows. The launcher `./zephyr` builds the Release tool as needed. Every CLI example also works with `dotnet artifacts/bin/Zephyr.CommandLine/release/zephyr.dll` in place of `./zephyr`. Build output, local NuGet packages, proof archives and reports belong in `artifacts/`.

## Review an agent's change

Point a coding agent at the [Zephyr C# skill](skills/zephyr-csharp/SKILL.md). Use [`--format agent`](docs/agents.md#request-a-compact-result) for a compact JSON response with input witnesses and `--report FILE` to retain every proof obligation for review.

The [budget exercise](examples/AgentWorkflow/TASK.md) includes three proposed edits and a [stale DLL](examples/AgentWorkflow/TASK.md#check-the-dll-that-will-ship) with an outdated public guard. Run these individually. The first two commands intentionally return exit code 1.

```sh
p=examples/AgentWorkflow
./zephyr verify "$p/Regression.zcs" --lock "$p/contracts.lock.json" --json
./zephyr verify "$p/Weakened.zcs" --lock "$p/contracts.lock.json"
./zephyr compare "$p/Baseline.zcs" "$p/Repair.zcs" --lock "$p/contracts.lock.json"
```

* **Regression** adds two signed integers before comparing them to the budget. With a budget of 1, 1 already spent, and a request of 2,147,483,647, that addition wraps. Zephyr finds a path that grants more than the remaining allowance.
* **Weakened** removes the two postconditions that catch this. Its local proof succeeds. The reviewed lock rejects the new contract with `ZPH3001`.
* **Repair** compares the request to the remaining allowance. `compare` verifies the candidate and checks its emitted CIL against the original source behavior, including choices the postconditions leave open.

To [hand off a review](docs/certificates.md#check-a-two-revision-review), add `-o Budget.dll --evidence review.json --certificate proof.json` to `compare`. Another agent can replay both revisions with `replay --compare` and check the proof against the exact DLL. For an intentional [policy upgrade](examples/AgentUpgrade), use `refine` and `replay --refine` to check what existing callers can still rely on.

For continuous feedback, [watch a working copy](docs/build.md#watch-a-working-copy) with `./zephyr watch examples/AgentPolicies --all --json -o artifacts/Policies.dll`. Zephyr reuses eligible proofs and writes the new DLL only after its source and CIL checks pass.

[AgentLeases](examples/AgentLeases) uses a `readonly record struct` and a proof procedure to prevent an earlier attempt from completing a retry on the same worker. Its walkthrough includes a fault, a machine-readable witness and an independently checkable certificate.

The [ordered scheduling example](examples/AgentDecisions) proves relationships across named tuple fields, including the number of calls to run, their exact charge and the balance. Generated guards protect its public entry points. The same policy can run in .NET or as a [native library](docs/native.md#tuple-layout) called from C or C#.

[AgentCommands](examples/AgentCommands) routes `read` and `apply_patch` by exact name. Follow [an agent's patch](examples/AgentCommands/README.md#review-an-agents-patch) through a prefix bug, a broken caller, a changed contract and a verified repair. The host checks 8,192 single-byte edits to the two names.

[AgentInbox](examples/AgentInbox) reads chunked requests and logs only `Read`, `Review` or `Reject`. Run [the review](examples/AgentInbox/README.md#review-an-agents-patch) to catch merged requests, misplaced separators and a tool-name prefix bug. Then check an equivalent parser against the compiled code.

[AgentTelemetry](examples/AgentTelemetry) lets an agent choose a dashboard palette. With [`depends on`](docs/language.md#result-dependencies), Zephyr checks that two completions in the same public category receive the same color. [Try an edit](examples/AgentTelemetry/README.md#review-an-agents-patch) that uses an otherwise valid color to reveal a private request ID.

[AgentBatch](examples/AgentBatch) lets an agent reorder four approved jobs without dropping or repeating a slot. [Try removing its temporary buffer](examples/AgentBatch/review.sh). Zephyr finds an input that the first write would corrupt and checks the repaired native object and its .NET bindings.

[AgentOutbox](examples/AgentOutbox) inserts a priority job into an occupied queue. Zephyr infers what each backwards loop has copied and what remains unread. The [review script](examples/AgentOutbox/review.sh) catches a forward traversal that destroys pending work and certifies a replacement using span operations.

[AgentPlan](examples/AgentPlan) checks the entire response from a plan reviewer before allowing a step. Try removing that scan. Zephyr shows why a valid index alone cannot justify the call, and the [standalone checker](docs/certificates.md#quantified-domains) checks the proof about every decision byte. Then [replace the loop with a range search](examples/AgentPlan#replace-the-scan-under-review) and prove the generated .NET guard still rejects an invalid batch before entering native code.

[AgentDispatch](examples/AgentDispatch) checks every possible permission byte and tool number, including values missing from the enum declarations. It proves that a publish request always needs review and that an approval for an earlier revision cannot release the batch. [Review a table-driven rewrite](examples/AgentDispatch/README.md#replace-branches-with-a-lookup-table) and catch a single entry that permits automatic publication.

[AgentEnvelope](examples/AgentEnvelope) verifies a binary protocol for applying an approved patch. A change in byte order, an extra trailing byte or a different payload can invalidate the approval. The same code runs in .NET and as a native library.

[AgentFrames](examples/AgentFrames) builds a request with array spreads, routes it using C# list patterns and creates a redacted log entry. Review two edits that can change the selected tool or admit undeclared bytes. Check that in-place framing preserves the original payload, masking leaves the request intact and the span parser allocates nothing.

[AgentReplay](examples/AgentReplay) checks tool receipts after a reconnect. Use [`forall` and `exists`](docs/language.md#quantified-expressions) to prove strict ordering, identify the first disagreement and locate the earliest receipt for a request. A broken comparison produces a two-entry counterexample.

[AgentStream](examples/AgentStream) resumes output after the reconnect. Review a patch that accidentally clears an undelivered byte. Verify the repaired overlap-safe copy, redaction and all-or-nothing append of a UTF-8 review marker from C# through the native instructions. Then check the [compact certificate](docs/certificates.md#compact-certificates) against the object file and its C# bindings.

[AgentAudit](examples/AgentAudit) uses `ensures on throw (InvalidOperationException)` to prove that rejecting a patch preserves the queued revision. A behavior comparison also catches a lost audit write on the way out.

The [retry quota example](examples/AgentQuotas) uses `refined int spent = 0 where spent >= 0 && spent <= budget;`. A bad edit points back to the invalid increment with the proposed value and the live limit. Zephyr carries the bound through loops and erases the predicate at compile time.

In [AgentLemmas](examples/AgentLemmas), an agent can introduce a private recursive `lemma` to prove that a batch reservation always covers the actual cost of every tool call. Two methods reuse that proof under an unchanged review lock. Each compiled caller reads only the batch length.

[VS Code](docs/editor.md#review-unsaved-edits) can pin the reviewed lock and show contract changes on unsaved edits. A lock is effective only if reviewed independently. In CI, load it from a trusted revision, and protect the verifier, build configuration and selection of inputs. [Agent integration](docs/agents.md) covers these boundaries, JSON and SARIF, and the local MCP server.

## Choose the verification boundary

| Goal | Command | Evidence |
| --- | --- | --- |
| Check C# with attributes or `.zcs` syntax | `verify` | Symbolic obligations over Roslyn operations, including inductive loop proofs and buffer permissions |
| Check the emitted IL | `verify --il` or `build --il` | Source obligations plus CIL safety, postconditions, return values, buffer contents and [checked public entry points](docs/verification.md#checked-managed-entry-points) |
| Share a policy [across projects](examples/AgentLibraries) | `build --export` and `verify --library Policy.dll` | Recheck dependency source and implementation, then prove the caller obeys the imported contract |
| Preserve a reviewed interface | `verify --lock FILE` | Checked signatures, effects, contracts and their bound meanings |
| Preserve behavior across a refactor | `compare BEFORE AFTER` | Verified candidate CIL and agreement on results and [memory effects across loop rewrites](examples/AgentBufferReview) |
| Review a proposed contract upgrade | `refine BEFORE AFTER --lock FILE --il` | Prove the new API preserves existing callers' [rights and guarantees](examples/AgentUpgrade) |
| Emit a [native leaf library](docs/native.md) | `native --target` with `osx-arm64`, `linux-arm64` or `linux-x64` | Source, CIL and independently decoded native instructions, including [span loops](examples/NativeBuffers) |
| Call native code from [managed C#](examples/NativeClient) | `native --bindings Kernels.g.cs` or [SDK native mode](docs/build.md#native-projects) | [Validated binding source](docs/native.md#binding-validation), guard proofs and replayable digests |
| Ship a [standalone Linux policy command](examples/AgentLabel) | `native --exe --target linux-x64 -o label.elf` | ELF layout and startup checks, argument scan proof and exact entry function bytes |
| Independently check [a proof certificate](docs/certificates.md) | `verify --evidence E --certificate C` followed by `zephyr-check E C` | A witness or checked refutation for every archived formula, with no solver needed by the reviewer |
| Recheck an archive | `replay --evidence FILE` | Fresh extraction plus solver replay of matching obligations |

Unsupported constructs, inconsistent requirements, solver timeouts and empty verification sets fail. An archive is replayable evidence for this toolchain. Ordinary verification trusts Zephyr and Z3. An [optional certificate](examples/AgentCertificates) lets a reviewer check the logical results independently. The reviewer still needs a trusted extraction of the formulas. No result covers arbitrary CLR behavior, JIT output, an external linker, concurrent interference or the correctness of the user-written specification.

## Explore the monorepo

| Area | Start here |
| --- | --- |
| [Language reference](docs/language.md) | [Dialect parser](src/Compilers/CSharp/Zephyr.CSharp/DialectParser.cs), [contract API](src/Contracts/Zephyr.Contracts), [Roslyn analyzer and generator](src/Analyzers/Zephyr.Analyzers) |
| [Verification model](docs/verification.md) | [Proof engine](src/Compilers/Verification/Zephyr.Verification), [native code generation](src/Compilers/Native/Zephyr.Native) |
| [Independent checking](docs/certificates.md) | [Proof reader and checker](src/Compilers/Proofs/Zephyr.ProofChecking), [standalone tool](src/Tools/Zephyr.ProofChecker) |
| [Self-verification](docs/self-verification.md) | [Bootstrap compiler](src/Compilers/Bootstrap/Zephyr.Bootstrap), [compiler verification target](eng/Zephyr.SelfVerification.targets) |
| [Build and package guide](docs/build.md) | [CLI](src/Compilers/CommandLine/Zephyr.CommandLine), [MSBuild targets](src/Build/Zephyr.Sdk), [engineering scripts](eng) |
| [Editor setup](docs/editor.md) | [VS Code extension](src/Editors/VSCode), [language server](src/Tools/Zephyr.LanguageServer) |
| [Agent workflow](docs/agents.md) | [MCP server](src/Tools/Zephyr.Mcp), [agent client](examples/AgentClient), [tool policy host](examples/AgentHost) |
| [Examples](examples/README.md) | [Compiler tests](tests/Zephyr.Tests), [end-to-end checks](tests/Zephyr.IntegrationTests) |
| [Performance](docs/performance.md) | [Incremental verification](benchmarks/Zephyr.Benchmarks), [native kernels](benchmarks/Native) and [vectorized loops](docs/native.md#vectorized-loops) |

The [architecture guide](docs/architecture.md) explains how [Anthropic's Rattle](https://github.com/anthropics/rattle) influenced Zephyr's design. Zephyr uses published Roslyn APIs and its own front end, proof engine and native backend. See [third-party notices](THIRD-PARTY-NOTICES.md).
