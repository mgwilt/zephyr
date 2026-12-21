# Verification in an agent workflow

The [Zephyr C# skill](../skills/zephyr-csharp/SKILL.md) gives an agent the review commands and explains how to act on a failure. Copy the whole `skills/zephyr-csharp` directory into the skills location supported by your agent, or point the agent at the file in a trusted checkout. The skill does not install a compiler or run a server.

## Request a compact result

Use `--format agent` when sending diagnostics to a coding agent. Add `--report` to save the full result for a reviewer.

```sh
p=examples/AgentLeases
./zephyr verify "$p/Policy" --all --checked --il --lock "$p/contracts.lock.json" \
    --format agent --report artifacts/leases-review.json
```

The CLI returns a single line in the `zephyr.agent/v1` format shared with MCP. `statistics` counts methods, proof-only lemmas, reused results, obligations and errors. `methods` retains every identity, location, contract hash, dependency list, available code digests, proof count and proposed contract change. `diagnostics` contains the same locations, hints, counterexamples and contract edits as `--json`. Only the full report includes every clause and obligation by default. Use `--evidence` when the reviewer also needs the solver inputs.

`files.report` names the full report if requested. `files.binary` and `files.lock` describe inputs. Only successful checks can return `files.artifact`, `files.evidence` or `files.certificate`. An old file at a requested destination may still exist after a failure. Check the current exit code and `success` before selecting an artifact. In `watch --format agent`, consume one response per line.

In [AgentInbox](../examples/AgentInbox/README.md#review-an-agents-patch), an agent changes the first-match search to a last-match search. The report shows two LF bytes, `$result` of 2 and `$index` of 0. A useful regression test feeds those bytes in one read and then in separate reads. Both must produce two rejections. A change to the separator also invalidates the dependent classifier. Resolve the earliest failed contract before treating downstream diagnostics as separate bugs.

## Choose a trusted baseline

Review the method signatures, effects, exceptional cases and predicates separately from a proposed implementation. The checker cannot discover an unstated requirement. Use a behavioral comparison when a refactor should preserve even the choices left open by the contract.

```sh
./zephyr lock examples/AgentWorkflow/Baseline.zcs -o artifacts/reviewed.json
./zephyr verify examples/AgentWorkflow/Repair.zcs --lock artifacts/reviewed.json --all --il --json
./zephyr compare examples/AgentWorkflow/Baseline.zcs examples/AgentWorkflow/Repair.zcs
```

`lock` writes only after successful verification. Replacing an existing lock requires `--force`. The lock covers the exact set of executable verified methods, signatures, verification attributes, parameter permissions and ordered method clauses. The fingerprint includes bound constants, enum definitions and transitive [model definitions](../examples/AgentRules). It ignores ordinary implementation choices, loop annotations and private proof procedures. A new executable verified method also needs review. Lock files are plain data, with no signature or authentication.

For a pull request, obtain the baseline code, lock, allowed input list, tool versions and build policy from the protected base revision. Run the trusted CLI on candidate text before running any build scripts supplied by the patch. The CLI parses the supplied source directly. An MSBuild project can execute arbitrary build steps. Use your existing isolation and review controls when building candidate projects.

On a mismatch `ZPH3001` reports the method and a `contractChange` object in JSON, SARIF properties and MCP. The `kind` distinguishes `added`, `removed`, `signature`, `clauses` and `binding`. To show the edit, replace the `removed` sequence at the zero-based `clauseOffset` with `added`. The sequences preserve duplicate clauses and their order. A binding change has no text edit. Inspect the reviewed and candidate hashes and look for changes in constants, model definitions or binding settings. A reviewer still decides which changes to accept.

[AgentDispatch](../examples/AgentDispatch) demonstrates a change that leaves every method body and clause untouched. Renumbering a permission bit changes the meaning of existing grants. The lock records the enum declarations in signatures and specifications, including tuple fields and span elements.

[AgentAllowance](../examples/AgentAllowance) gives an agent freedom to tune batch size. A return type `Window<start, queue.Length>` and a progress clause protect the scheduler. Review the predicate alongside the method signature. Its definition affects the lock even if every annotation is unchanged. Use `compare` when a new scheduler must also use exactly the same batching strategy.

[AgentLeases](../examples/AgentLeases) demonstrates a worker retry. A record holds the owner, generation, attempt count, state and charge flag. `Restart` composes two verified transitions. A proof procedure checks that a late success cannot change the current lease. The negative patch removes a generation check. Its witness reports the two generation values, the worker and the resulting charge.

## Review intentional contract changes

Choose the check according to the task authorized by the maintainer.

| Task | Use | What can change |
| --- | --- | --- |
| Fix a defect with a fixed specification | `verify --lock` | Implementation details and behavior inside the specification |
| Preserve existing behavior | `compare` | Implementation details including the choice of equivalent expressions |
| Broaden a policy compatibly | `refine` | The valid input domain can grow, guarantees can become stronger and behavior left open by the old contract can change |

If a second agent reviews the decision, [archive the two revisions together](certificates.md#check-a-two-revision-review). Preserve the protected source and lock outside the candidate's control. Recheck the accepted DLL with `replay --compare` for a refactor or `replay --refine` for a compatible change. A proof of the candidate alone leaves the question of compatibility open.

```sh
p=examples/AgentUpgrade
./zephyr refine "$p/Reviewed.zcs" "$p/Expanded.zcs" --all --lock "$p/contracts.lock.json" --il -v
```

In [this exercise](../examples/AgentUpgrade), the exact lock protects the original declarations. The new policy must continue to accept every previously valid call (`ZPH3003`) and every outcome it permits must satisfy the old guarantees (`ZPH3004`). `$allowedResult` describes a hypothetical return admitted by the new contract. A reporter should distinguish this from `$result` produced by the body. Review the other obligations on effects (`ZPH3005`), exceptions (`ZPH3006`), writes and borrowing (`ZPH3007`).

The JSON field `methods[].reviewedChange` describes the proposed edit even when refinement succeeds. Request `--report` for a combined review record. The command never updates a lock. Any promises about previously excluded inputs need separate review. See the [refinement rules](verification.md#contract-refinement) for the exact scope.

[AgentAudit](../examples/AgentAudit) illustrates a failed patch. A clause can ensure a failed request preserves the queue. A `compare` run additionally checks the precise exception construction and every visible write before an exceptional exit. When reviewing an upgrade, `refine` rejects a weaker promise on a failure path even if both implementations happen to preserve it.

## Review a search optimization

[AgentPlan](../examples/AgentPlan#replace-the-scan-under-review) replaces a `foreach` loop with a single search under the original lock. Check which value the predicate excludes. A set with values 1 and 3 excludes 2. An interval from 1 to 3 includes it. Try an unknown byte after an approved step and test a zero-length plan.

For `ZPH2022`, inspect the view length and the signedness and order of the two endpoints. Restore the intended order or handle the reversed case before calling the search. Silently sorting the bounds can change which items the policy accepts. A [quantified guard](language.md#quantified-guards) can express an empty mathematical interval directly.

## Review an overlapping copy

Ask an agent to prepend one job to an [outbox](../examples/AgentOutbox) without allocating. When source and target overlap, prove that the completed suffix equals the old input and that no earlier write changed a pending read. Reversing the loop also changes the proof needed for a search. The last occurrence of a worker has no matching element **after** it. The example checks both the replacement and a rollback with `compare`, under the same checked-arithmetic lock.

When the order comes from the agent, a fixed traversal direction can still lose items. [AgentBatch](../examples/AgentBatch) accepts any permutation of four approved slots. Give the agent the reviewed lock and ask it to eliminate the staging copy. In the `Direct.json` witness, subtract `approved.Start` from `output.Start` to place the two windows in one queue. Decode `order` two bits at a time and replay the writes. Adding a disjointness requirement would remove in-place scheduling from the public contract.

## Review a result dependency

In [AgentTelemetry](../examples/AgentTelemetry), a dashboard may use the tool category to choose a color. An edit assigns a different legal color to one private request ID. A check of each return's range still succeeds. `depends on Category(item);` requires equal colors for *every pair* of completions in the same category.

For `ZPH2021`, pair `item` with `$other.item` and compare `$observation` with `$otherObservation`. They agree. Inspect `$result` and `$otherResult` to see where the distinction appeared. A useful test supplies both inputs and checks equality while avoiding a fixed palette. Fields that also differ between the inputs are clues. The model does not claim to minimize those differences or identify a unique cause.

Keep the observation, its models and the input domain under review. Adding an ID to the observation makes disclosure permissible. `verify --lock` detects the edit. `refine` independently rejects a candidate that splits a previously indistinguishable pair with `ZPH3009`. A narrower observation can be a valid strengthening even if the ordinary result guarantees stay unchanged.

## Automated repair

1. Give the agent a narrow edit scope and the diagnostics from `verify --lock … --json`. Run it from the same working directory after each change.
2. Check `success` and the process exit code. Use `diagnostics[].location` for the failure and `related` for the relevant clause or callee. Positions use one-based UTF-16 line and column numbers, with exclusive ends.
3. Reproduce the failure if possible. Witness values are strings to preserve full integer precision. `$result` is the returned value. `$index` and `$length` identify an invalid access. Compare `$source` with `$cil` for a CIL mismatch or `$candidate` for a pair of source exits. Buffer starts are relative positions in the abstract memory, with up to eight example elements.
4. Keep the contract fixed. A write-permission failure requires a valid ownership argument. An invariant failure can point to a missing inductive hypothesis. A timeout supplies no evidence of correctness. A symbolic loop-head witness or an underspecified callee need not correspond to a concrete execution.
5. Reverify all dependencies. For a behavior-preserving refactor in the [CIL subset](verification.md), also run `compare`. A memory counterexample can include `$buffer`, `$index`, `$sourceElement` and either `$cilElement` or `$candidateElement` as in the [transcript review](../examples/AgentBufferReview). For release builds use fresh verification and save evidence for the exact inputs.

Use `--format sarif` to emit machine-readable code locations for review tools. `--report PATH` separately saves a JSON report even on proof failure. `watch --json` produces a compact JSON document for each update. It reports missing inputs and unreadable review files as failures and rechecks when they return. [Watch mode](build.md#watch-a-working-copy) can also rebuild the DLL with `-o`, reusing successful source, managed and native library proofs when their inputs and dependencies permit it. `statistics.reused` gives the number of reused methods. Treat the latest report as authoritative. A previous archive or binary may remain on disk after a later failure.

For a managed policy, pair the reviewed source and lock with `--il --binary Policy.dll` from your trusted build. The [stale artifact exercise](../examples/AgentWorkflow/TASK.md#check-the-dll-that-will-ship) produces `ZPH4003` when the wrapper rejects an allowed call. Treat this as a build or boundary mismatch before changing the policy.

## Review a proof from a separate job

The [patch gate example](../examples/AgentCertificates) lets a trusted build issue a certificate for an agent's change. Use `--evidence E --certificate C` and keep the expected evidence digest outside the agent's edit scope. The separate `zephyr-check` tool verifies the archived logic and the supplied files against those digests without running the submitted code. A certificate from an untrusted producer could prove the wrong problem. Check the inputs and perform [fresh extraction](certificates.md) on infrastructure you control.

## Give an agent room to explain the implementation

When replacing a loop with a span operation, introducing a loop or changing its direction, use `compare` with two `[Total]` methods. In the [masking example](../examples/AgentBufferReview) the original grows a masked prefix and the candidate grows a masked suffix. The candidate can update its own invariant while leaving the reviewed contract intact. If `ZPH4002` describes an impossible return, check whether either invariant admits that state. Each proposed invariant must hold at entry and after every iteration.

Allow edits to assertions, [ghost locals](language.md#proof-only-locals) and loop invariants inside a verified body while holding the public contract fixed. In [the ledger example](../examples/AgentProofs/Accounting.zcs), an agent can introduce a logical total, prove it equals the sum of the completed prefix and relate it to a runtime balance. It can add a snapshot to localize a bad write. An assertion failure reports available ghost values under names such as `$ghost.pending[0]`. Each additional expression must be safe and every claimed assertion must be proved.

If the failure appears far from a bad assignment, [refine a local](language.md#refined-locals) with the range or relation it should maintain. `ZPH2019` gives the failing update, the predicate and the live scalar or tuple values under `$local.`. In [RetrySlots](../examples/AgentQuotas), the diagnostic points to the first increment above the quota. Keep the final result guarantee in the reviewed method contract.

When a bound needs induction, an agent can add a [private lemma](../examples/AgentLemmas) without changing the lock. Use `prove` at call sites so that overload resolution cannot silently introduce runtime work. The CLI counts helpers in `statistics.methods` and separately in `statistics.lemmas`. A helper has `isLemma: true` and verification layer `lemma`. Fix the failed helper first if the callers report `ZPH1008`.

An agent replacing an all-pairs scan with adjacent checks can omit a nonadjacent duplicate. The [permission example](../examples/AgentPermissions) shows how to turn `$leftIndex`, `$rightIndex` and the two reported values into a regression case.

For a method with several outputs, inspect each named field in the witness. The [scheduling example](../examples/AgentDecisions) shows why checking a decision alone misses a debit on a denied call. A failing translation comparison reports the expected `$source` fields alongside `$cil`, `$arm64` or `$x64` fields. For example, a mismatch in `$x64.Balance` can reveal that the machine code returned the wrong balance even when the approval flag matched.

## Use the MCP server

Run `./build.sh`. The following client configuration launches the built server. Replace the absolute path with the location of your checkout. Alternatively install the local `Zephyr.Mcp` tool as described in the [build guide](build.md) and set `command` to the installed `zephyr-mcp` executable with no arguments.

```json
{
  "mcpServers": {
    "zephyr": {
      "command": "dotnet",
      "args": ["/absolute/path/to/zephyr/artifacts/bin/Zephyr.Mcp/release/Zephyr.Mcp.dll"]
    }
  }
}
```

The server uses the [official C# MCP SDK](https://github.com/modelcontextprotocol/csharp-sdk) over standard input and output. It has no network listener, project loader or filesystem tool. It parses complete virtual documents using the local framework, Roslyn and Zephyr references. No submitted program is executed. This is a local development tool, not an isolation boundary for hostile clients.

| Tool | Arguments | Response |
| --- | --- | --- |
| `zephyr_verify` | `sources` plus optional `contractLock`, `checkIl`, `requireAll`, `nativeTarget`, `nativeExecutable` and `includeObligations` | Success, diagnostics, witnesses, contract hashes, dependencies and counts |
| `zephyr_compare` | `baseline` and `candidate` with optional `contractLock` and `includeObligations` | Behavior comparison, including differing return values and buffer elements |
| `zephyr_refine` | `baseline` and `candidate` with optional `contractLock`, `checkIl` and `includeObligations` | Contract compatibility, changes and witnesses for rejected calls or permitted outcomes |
| `zephyr_contracts` | `sources` | A proposed `contractLock` for independent review after successful verification |
| `zephyr_explain` | `code` | Explanation and repair guidance for a Zephyr diagnostic |

Each tool that accepts source code also accepts `checkedArithmetic`. Set it to `true` for projects built with `CheckForOverflowUnderflow` enabled. This matches the CLI's `--checked` setting for both sides of a comparison. The verifier enforces the supplied lock on reused proofs. A rejected lock or a proposed lock from `zephyr_contracts` leaves its last accepted snapshot intact.

For example, call `zephyr_verify` with this argument object.

```json
{
  "sources": [
    {
      "path": "Policy.zcs",
      "text": "static class Policy { static verified int Cost(int n) requires n >= 0; ensures result >= 0; => n + 1; }"
    }
  ],
  "checkIl": true
}
```

The candidate fails for `n = 2147483647`. Handle `isError` for a malformed tool request and `structuredContent.success` for proof acceptance. The payload also appears in the text content block. The default is `requireAll = true` and `checkIl = false`. Each set admits 1–32 virtual files totaling up to 524,288 UTF-16 code units. File names must be distinct relative paths ending in `.cs` or `.zcs`. Requests run one at a time and honor cancellation with a 30-second verification budget.

Set `includeObligations` to `true` for per-method `checks` with layer, outcome and original location. With `checkIl`, an annotated entry point has a `guardSha256` and `guard` obligations for the public wrapper alongside the private `cilSha256`. Set `nativeTarget` to `linux-arm64`, `osx-arm64` or `linux-x64` for in-memory CIL and machine-code checks. On success, `nativeObjectSha256` identifies the whole relocatable object and `nativeSymbols` identifies the validated function bytes. Rebuild from the reviewed sources with the same toolchain and compare the CLI report before linking. For [single-argument Linux commands](native.md#standalone-linux-commands), set `nativeExecutable` to `true` and supply a Linux `nativeTarget`. Compare `nativeExecutableSha256` and `nativeEntryPoint` with the CLI output. The server writes no artifacts.

Run the [complete C# client](../examples/AgentClient/Program.cs) with `dotnet run --project examples/AgentClient -c Release --no-build`. Pass `-- /path/to/zephyr-mcp` to exercise a separately installed server. This deterministic client submits proposed edits from files, so no model credentials or external services are needed. It prints a budget witness and the exact obligations removed by a second proposal. It checks three policy upgrades against a reviewed contract, then compares five transcript patches. It requests Linux Arm64 and x64 digests for the three that preserve behavior.
