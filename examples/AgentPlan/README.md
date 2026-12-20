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

## Check the original DLL

```sh
p=artifacts/reports/plan-Release
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
  "$p.proof.json" "$p.rup.json" --binary artifacts/bin/AgentPlan/release/AgentPlan.dll \
  --lock examples/AgentPlan/contracts.lock.json --json
```

Expect `certificateSchema` to be `zephyr.rup/v3`, `domains` to be 3 and `quantifiedDomains` to be 1. The checker requires evidence that the private helper has at least one legal input. A few successful reads alone cannot show that a claim holds over the entire view. The certificate supplies a model of the inputs and a [proof that no index breaks the claim](../../docs/certificates.md#quantified-domains). This witness establishes that the preconditions are satisfiable. Separate proofs establish correctness for **every** legal input.

Use `--expect` with an evidence digest from a trusted extraction when a different machine produces the certificate. The [compiler review](../AgentCompiler) shows how Zephyr checks the decoder for those model bits.
