# Zephyr examples

Run commands from the repository root after `./build.sh` or `build.cmd`. The examples are separate source sets. Some files are deliberately invalid and several are alternative revisions of one program. Verifying the entire `examples` directory as a single library will fail.

## Agent engineering

| Example | What to inspect | Run |
| --- | --- | --- |
| [AgentWorkflow](AgentWorkflow/TASK.md) | Reproduce an overflow, hold the postconditions fixed, repair the method and replay its evidence | `./zephyr verify examples/AgentWorkflow/Repair.zcs --il --lock examples/AgentWorkflow/contracts.lock.json` |
| [AgentCompiler](AgentCompiler/README.md) | Review an Arm64 change and edits to the proof checker. Catch a stale DLL, inverted gate, invalid cache key, changed truth table, wrong sign bit and overlapping table bytes | `./examples/AgentCompiler/review.sh` |
| [AgentAllowance](AgentAllowance) | Reuse named bounds across token grants and queue windows. Let an agent tune batching while preserving capacity and progress | `dotnet run --project examples/AgentAllowance -c Release --no-build` |
| [AgentCertificates](AgentCertificates) | Have an agent change a single-use patch policy. Verify the native object, generated bindings and lock, then check the archived logic without a solver | `dotnet run --project examples/AgentCertificates -c Release --no-build` |
| [AgentCommands](AgentCommands) | Catch a prefix bug in a command parser, follow the error into a caller and prove a repair equivalent | `./examples/AgentCommands/review.sh` |
| [AgentInbox](AgentInbox) | Keep partial requests between reads. Verify the first and last terminators, classify without logging arguments and review a parser rewrite | `./examples/AgentInbox/review.sh` |
| [AgentTelemetry](AgentTelemetry) | Declare which inputs can affect a dashboard. Inspect two executions that expose a private ID through an otherwise valid color | `./examples/AgentTelemetry/review.sh` |
| [AgentBatch](AgentBatch) | Reorder approved slots in place, reject duplicates without a partial write and replay a counterexample to removing the temporary buffer | `./examples/AgentBatch/review.sh` |
| [AgentOutbox](AgentOutbox) | Preserve pending jobs during an overlapping right shift, find the last duplicate worker and clear only unused slots | `./examples/AgentOutbox/review.sh` |
| [AgentPlan](AgentPlan) | Replace a validation loop with a range search, catch widened approvals and certify the native binding's quantified guard | `./examples/AgentPlan/review.sh` |
| [AgentUpgrade](AgentUpgrade) | Review a wider input domain while retaining previous budget guarantees | `./zephyr refine examples/AgentUpgrade/Reviewed.zcs examples/AgentUpgrade/Expanded.zcs --lock examples/AgentUpgrade/contracts.lock.json --il` |
| [AgentEvents](AgentEvents) | Check byte framing, count completed lines, and [validate before rewriting](AgentEvents/Normalization.zcs) in two passes | `./zephyr verify examples/AgentEvents --all --target linux-x64` |
| [AgentReplay](AgentReplay) | Reconcile receipts after a disconnect. Detect duplicates, find the first discrepancy and check whether a request was recorded | `./zephyr verify examples/AgentReplay --all --il --checked --lock examples/AgentReplay/contracts.lock.json` |
| [AgentStream](AgentStream) | Recover pending tool output, mask a byte range and append a complete UTF-8 marker. Catch an edit that clears a header too early | `./zephyr verify examples/AgentStream --all --checked --target linux-x64 --lock examples/AgentStream/contracts.lock.json` |
| [AgentRefactor](AgentRefactor) | Both versions satisfy the same contract. One breaks the scheduler's tie rule | `./zephyr compare examples/AgentRefactor/Reference.zcs examples/AgentRefactor/Equivalent.zcs` |
| [AgentBufferReview](AgentBufferReview) | Catch a changed masking byte, then prove a reverse traversal and a bulk fill preserve the output | `./zephyr compare examples/AgentBufferReview/Reference.zcs examples/AgentBufferReview/Fill.zcs` |
| [AgentContext](AgentContext) | Remove stale tool output from a context window. Prove overlapping moves preserve later messages and clear vacated bytes | `dotnet run --project examples/AgentContext -c Release --no-build` |
| [AgentClient](AgentClient/Program.cs) | A real MCP client checks budget patches, identifies deleted clauses, catches a changed transcript byte and requests verified native digests for three valid rewrites | `dotnet run --project examples/AgentClient -c Release --no-build` |
| [AgentHost](AgentHost/Program.cs) | Process JSON Lines proposals. A host owns approvals, tool classification and request IDs. A verified policy computes all-or-nothing charges | `dotnet run --project examples/AgentHost -c Release --no-build` |
| [AgentPolicies](AgentPolicies) | Inspect independently usable policy kernels | `./zephyr verify examples/AgentPolicies --all --il -v` |
| [AgentProofs](AgentProofs/Accounting.zcs) | Track a separate proof-only ledger, snapshot an intermediate review record, and erase both before native emission | `./zephyr verify examples/AgentProofs --all --checked --target linux-x64` |
| [AgentPermissions](AgentPermissions) | Check the full deny list and identify repeated approvals with two independent positions | `./zephyr verify examples/AgentPermissions --all --lock examples/AgentPermissions/contracts.lock.json --target linux-arm64` |
| [AgentQuotas](AgentQuotas) | Attribute a rejected retry to its first invalid increment and verify the exact grant with a refined local | `./zephyr verify examples/AgentQuotas --all --lock examples/AgentQuotas/contracts.lock.json --target linux-x64` |
| [AgentLemmas](AgentLemmas) | Reuse one inductive proof for two constant-time reservation policies while keeping the lock fixed | `./zephyr verify examples/AgentLemmas --all --lock examples/AgentLemmas/contracts.lock.json --target linux-x64` |
| [AgentDecisions](AgentDecisions) | Verify that a denied call preserves both resources, schedule the longest affordable prefix and refund unused tokens | `dotnet run --project examples/AgentDecisions -c Release --no-build` |
| [AgentAudit](AgentAudit) | Preserve the queued revision on a failed patch and detect lost audit writes before throwing | `./zephyr verify examples/AgentAudit/Reference.zcs --il --all --lock examples/AgentAudit/contracts.lock.json` |
| [AgentDispatch](AgentDispatch) | Reject unknown permissions and stale reviews. Check a [lookup table](AgentDispatch/table.patch) against the original decision tree | `dotnet run --project examples/AgentDispatch -c Release --no-build` and `./examples/AgentDispatch/review.sh` |
| [AgentEnvelope](AgentEnvelope) | Verify a mixed-endian binary protocol, compare every patch byte with the approval and reject partial receipts | `dotnet run --project examples/AgentEnvelope -c Release --no-build` |
| [AgentFrames](AgentFrames) | Frame a proposal in place, reject undeclared bytes and redact an audit preview without changing the queued request | `dotnet run --project examples/AgentFrames -c Release --no-build` |
| [AgentLeases](AgentLeases) | Prove a late completion cannot charge a newer attempt, even when both use the same worker. Exercise the record in .NET and native code | `dotnet run --project examples/AgentLeases -c Release --no-build` |
| [AgentLibraries](AgentLibraries) | Keep the approval policy in a separate project. Reject a caller that omits the approval guard | `dotnet run --project examples/AgentLibraries/Runner -c Release --no-build` |
| [AgentRules](AgentRules/Review.zcs) | Share one revision check between a preview and a checked entry point. A change to the underlying rule changes the review lock | `./zephyr verify examples/AgentRules --all --il --lock examples/AgentRules/contracts.lock.json` |
| [AgentJournal](AgentJournal/Journal.zcs) | Stage a bounded record in stack storage. Prove that an overlapping payload survives and a short buffer never receives a partial record | `dotnet run --project examples/AgentJournal -c Release --no-build` |
| [AgentHandoff](AgentHandoff/Envelope.zcs) | Move a work buffer and borrow disjoint slices to stamp an envelope without changing its payload | `./zephyr verify examples/AgentHandoff --all --il` |

The host never executes a tool. Its [sample input](AgentHost/proposals.jsonl) includes an unapproved patch, a repeated request, a dry run, an unknown tool, a signed-overflow edge case and a negative estimate. Pass another JSON Lines path after `--` to try a different sequence. The contract verifies [Charge](AgentHost/Planner.zcs) given the host's inputs. Authentication, parsing, durable replay protection and concurrent budget updates remain application responsibilities.

For the scheduler regression, run these commands individually. The first verifies. The second returns `ZPH4002` because equal queue lengths were assigned to different workers.

```sh
./zephyr verify examples/AgentRefactor/ChangedTie.zcs --il
./zephyr compare examples/AgentRefactor/Reference.zcs examples/AgentRefactor/ChangedTie.zcs
```

### Verified policies

* [Token window](AgentPolicies/ContextBudget.zcs) reserves space for model output before admitting retrieved documents.
* [Patch review](AgentPolicies/PatchReview.cs) blocks automatic merge when checks fail, protected files change or contracts drift.
* [Retry policy](AgentPolicies/RetryPolicy.zcs) models idempotency, transient status codes and bounded exponential backoff.
* [Task leases](AgentPolicies/TaskLease.zcs) check generation, cancellation and expiry before a worker commits a result.
* [Tool permissions](AgentPolicies/ToolPolicy.zcs) restrict writes and intersect three capability masks.

## Library code

| Source set | Concepts | Command |
| --- | --- | --- |
| [ServiceKernels](ServiceKernels) | Overflow-safe midpoint and paging, ring buffers, inventory debits, event routing | `./zephyr verify examples/ServiceKernels --all --il` |
| [ControlFlow](ControlFlow) | Exact declared exceptions, recursive halving, undefined enum values, a loop with `continue` | `./zephyr verify examples/ControlFlow --all --il` |
| [CheckedBoundary](CheckedBoundary) | Call an erased private reservation kernel through a generated runtime guard | `dotnet run --project examples/CheckedBoundary -c Release --no-build` |
| [Buffers](Buffers) | Spans, array nullability, aliasing, quantifiers, termination and write permissions | `./zephyr verify examples/Buffers --all --il -v` |
| [AgentLabel](AgentLabel/README.md) | A standalone Linux command verifies proposed artifact labels against a locked model | `./zephyr native examples/AgentLabel --target linux-x64 --exe --lock examples/AgentLabel/contracts.lock.json -o artifacts/label.elf` |
| [AgentAccounting](AgentAccounting/Charges.zcs) | Sum eight usage counters and prove exact [batch totals and refunds](AgentAccounting/Ledger.zcs) | `./zephyr verify examples/AgentAccounting --all --checked --target linux-x64` |
| [Native](Native) | Compile and check Arm64 and x64 code, link a C client, compare results with independent C expressions | `./eng/test-native.sh` |
| [NativeBuffers](NativeBuffers) | First delimiter, transcript flattening, latest status in a signed interval and overlapping 64-bit owner-table moves | `./zephyr verify examples/NativeBuffers --all --target linux-arm64` |
| [NativeTuples](NativeTuples/Receipt.zcs) | Tie a tool receipt to an approved revision and preserve a UTF-16 channel, signed status and full timestamp across the [C ABI](../docs/native.md#tuple-layout) | `./zephyr native examples/NativeTuples --all --target linux-x64 -o artifacts/receipt.o --bindings artifacts/Receipt.g.cs` |
| [NativeClient](NativeClient/Program.cs) | [Generate C# bindings](../docs/native.md#calling-a-kernel-from-net), reject stale approvals and overlapping writes, then call verified native kernels from .NET | `dotnet run --project examples/NativeClient -c Release` |

### Buffers

* [Prefix copy](Buffers/Copy.zcs) proves source separation, prefix equality and preservation of the destination suffix. [Duplicate](Buffers/Duplicate.zcs) calls it in place using disjoint halves.
* [Swap](Buffers/Exchange.zcs) gives a helper exclusive access to two adjacent queue slots. Passing intersecting slices is rejected.
* [Packet status](Buffers/Packet.zcs) gives a helper write permission to a single byte. Its caller proves the first and last bytes still match their old values.
* [Network header](Buffers/Header.zcs) combines two bytes and checks the advertised payload length with a short-circuit guard.
* [First match](Buffers/Lookup.cs) uses `ForAll` to establish that no earlier index contains the search key.
* [Redaction](Buffers/Redaction.zcs) zeros the used prefix and leaves scratch space unchanged.
* [Transcript queue](Buffers/TranscriptQueue.zcs) compacts overlapping storage and clears only the stale bytes. [Uninitialized record](Counterexamples/UninitializedRecord.zcs) exposes a stack cell that nobody wrote.
* [Transcript frame](Buffers/TranscriptFrame.zcs) returns borrowed header and payload views, then updates only the permitted bytes. [Wrong borrow](Counterexamples/WrongBorrow.zcs) returns the right number of bytes at the wrong offset.

## Negative cases

Each file in [Counterexamples](Counterexamples) names the expected diagnostic on its first line. The integration tests run every file and check the code and source path. The following commands intentionally fail verification and then explain the problem.

```sh
./zephyr verify examples/Counterexamples/OffByOne.zcs --json
./zephyr explain ZPH2005
./zephyr verify examples/Counterexamples/ExclusiveOverlap.zcs
./zephyr explain ZPH2013
./zephyr verify examples/Counterexamples/ShrunkBudget.zcs
./zephyr explain ZPH2019
```

For the complete command-line regression suite, run `dotnet test tests/Zephyr.IntegrationTests`. For isolated package installation checks, run `./eng/test-packages.sh` after a Release build.
