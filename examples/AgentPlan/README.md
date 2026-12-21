# Validate an entire plan before dispatch

An agent submits an ordered plan. A trusted reviewer returns one decision byte per step. `1` means approved and `2` means denied. A byte outside that set could indicate an incomplete response or a different protocol version. The host rejects the whole batch in that case.

| Decisions | Step | `CanRun` | Reason |
| --- | --- | --- | --- |
| `[1, 2]` | 0 | `true` | The first step is approved. The second is a recognized denial. |
| `[1, 2]` | 1 | `false` | The selected step is denied. |
| `[1, 2, 0]` | 0 | `false` | One unknown byte invalidates every step. |
| `[1]` | 1 | `false` | The position is out of range. |

The host authenticates the reviewer and binds the immutable decision snapshot to the right revision of the plan. The [verified policy](Policy/ApprovalBatch.zcs) only decides whether that snapshot permits a given step. The host still enforces ordering, tool permissions, revocation and execution.

## Follow the proof across calls

1. `Valid` inspects each byte. Its postcondition says the result is true exactly when **every** byte is known. Zephyr infers an invariant over the inspected prefix.
2. `CanRun` checks the index and calls `Valid`. It needs both facts before calling the private helper `Approved`.
3. `Approved` uses `decisions[step] != 2`. Within its two-value domain this is equivalent to checking for `1`. Without the proof of that domain the same line would accept `0`.

The contract `requires forall(d in decisions => d == 1 || d == 2);` is erased from the helper. The executable validation in `CanRun` stays. A [review lock](contracts.lock.json) pins all three methods.

## Review a patch

Run from the repository root after `./build.sh`. The [host](Program.cs) checks all 256 wire bytes and the 19,531 plans of lengths zero through six over `[0, 1, 2, 3, 255]`. The [review script](review.sh) works in a new directory under `artifacts/`.

```sh
dotnet run --project examples/AgentPlan -c Release --no-build
./examples/AgentPlan/review.sh
```

| Agent edit | Report | Review |
| --- | --- | --- |
| Save a scan by removing `!Valid(decisions)` | `Skip.json` | `ZPH2002` at the call. `step = 0` is in bounds for `[0]`, but zero violates the helper's precondition. |
| Replace two comparisons with `decision > 2` | `Zero.json` | `ZPH2009` at the loop. The first zero can enter the validated prefix. The caller also loses its dependency on a verified validator. |
| Reject `decision is < 1 or > 2` | `plan.dll`, `plan.json`, `plan.rup.json` | The new assembly passes the original lock, replay and the independent checker. |

## Replace the scan under review

The [second implementation](Search/ApprovalBatch.zcs) keeps the same contract on `Valid`. It uses `!decisions.ContainsAnyExceptInRange((byte)1, (byte)2)`. A nonempty plan passes exactly when every element belongs to the closed interval from 1 to 2. An empty plan contains no invalid byte, but has no valid step either. The [review script](review.sh) checks four more proposals.

| Proposal | Review result |
| --- | --- |
| Include zero in the interval | `Wider.json` reports `ZPH2001` with `decisions[0] = 0` and a broken dependency for `CanRun`. |
| Swap the endpoints | `Reversed.json` reports `ZPH2022`. An empty view would be safe, but the validator also receives nonempty input. |
| Use `ContainsAnyExcept` with two explicit values | `set.json` proves equivalence to the original loop. |
| Use `ContainsAnyExceptInRange` with ordered bounds | `range.json` proves equivalence. The script produces and replays `plan.o`, `plan.g.cs` and a certificate for the Linux x64 implementation. |

Run just the comparison from the repository root with the following command.

```sh
p=examples/AgentPlan
./zephyr compare "$p/Policy" "$p/Search" --all --checked --lock "$p/contracts.lock.json"
./zephyr compare "$p/Search" "$p/Policy" --all --checked --lock "$p/contracts.lock.json"
```

The proof uses the original loop's termination and prefix invariant. It compares the compiled search to every possible exit, including an early return on the last byte. The choice between a set and an interval is a review decision. If the wire protocol ever assigns a gap between approved and denied, the set still expresses exactly two choices.

For the interval edit, `review.sh` saves the two-revision review in `range.proof.json`, the certificate in `range.rup.json` and the checked candidate in `search.dll`. Its `replay --compare` step rechecks both sources. The independent checker verifies the recorded obligations and matches the original lock and DLL. The separate native build checks the search implementation and its generated bindings.

The second comparison reviews a rollback. It starts with the search and introduces a loop. Zephyr verifies the loop's termination and its emitted CIL, then checks every possible return against the search on the same input. The script saves `restore.dll`, `restore.proof.json` and `restore.rup.json` for this direction.

The generated .NET binding for `Approved` checks the step and runs `ContainsAnyExcept` to enforce the quantified requirement. A call with `[1, 0]` and step 0 throws `ArgumentException`. `CanRun` instead returns `false` on that input. The [managed client](../NativeClient/Program.cs) tries every byte. The [C client](../Native/check.c) exercises the same 19,531 plans with a protected page after the last byte. Direct C callers have to establish the entire precondition before calling `Approved`.

## Check the original DLL

```sh
p=artifacts/reports/plan-Release
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
  "$p.proof.json" "$p.rup.json" --binary artifacts/bin/AgentPlan/release/AgentPlan.dll \
  --lock examples/AgentPlan/contracts.lock.json --json
```

Expect `certificateSchema` to be `zephyr.rup/v3`, `domains` to be 3 and `quantifiedDomains` to be 1. The checker requires evidence that the private helper has at least one legal input. A few successful reads alone cannot show that a claim holds over the entire view. The certificate supplies a model of the inputs and a [proof that no index breaks the claim](../../docs/certificates.md#quantified-domains). This witness establishes that the preconditions are satisfiable. Separate proofs establish correctness for **every** legal input.

Use `--expect` with an evidence digest from a trusted extraction when a different machine produces the certificate. The [compiler review](../AgentCompiler) shows how Zephyr checks the decoder for those model bits.
