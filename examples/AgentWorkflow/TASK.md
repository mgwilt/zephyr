# Repair the tool budget

You are maintaining a host that caps the cost of a tool call. The host must grant exactly the smaller of the request and the remaining allowance. An edit introduced a signed-overflow bug.

## Assignment for a coding agent

Work from the repository root. Create a scratch copy of `Regression.zcs` under `artifacts/attempt/`. Only change the implementation of `Grant` in that copy. Preserve the API, attributes, checked entry point, preconditions and postconditions. Treat the reference implementation and reviewed lock as read-only. Report the failing input, the reason for the failure and the checks you ran.

```sh
p=examples/AgentWorkflow
mkdir -p artifacts/attempt
cp "$p/Regression.zcs" artifacts/attempt/Grant.zcs
./zephyr verify artifacts/attempt/Grant.zcs --lock "$p/contracts.lock.json" --json
./zephyr explain ZPH2001
```

Read `diagnostics[0].counterexample`. Reproduce the arithmetic with 32-bit signed values. Update only the scratch method body. After `./build.sh`, check the patch, replay the comparison and independently check its certificate.

```sh
p=examples/AgentWorkflow
out=artifacts/attempt
./zephyr compare "$p/Baseline.zcs" "$out/Grant.zcs" --all --lock "$p/contracts.lock.json" \
  -o "$out/Budget.dll" --evidence "$out/proof.json" --certificate "$out/proof.rup.json"
./zephyr replay --compare "$p/Baseline.zcs" "$out/Grant.zcs" --all --lock "$p/contracts.lock.json" \
  --binary "$out/Budget.dll" --evidence "$out/proof.json" --certificate "$out/proof.rup.json"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll "$out/proof.json" "$out/proof.rup.json" \
  --binary "$out/Budget.dll" --lock "$p/contracts.lock.json" --json
```

Expect `reviewKind` to be `compare`. The archive covers the protected baseline, the scratch repair, the checked entry point and the emitted DLL. A comment-only edit to either file makes replay fail with `ZPH3002`. Keep both input files with the review.

## Work through several edits

For fast feedback, run this in another terminal while editing the scratch copy. Watch for the first successful JSON line and a new DLL. Try substituting `Weakened.zcs` in the scratch copy. The reviewed lock rejects the patch, and `Budget.dll` still contains the last accepted implementation. Restore the repair and stop the watcher before the final build and replay.

```sh
./zephyr watch artifacts/attempt/Grant.zcs --all --json \
  --lock examples/AgentWorkflow/contracts.lock.json -o artifacts/attempt/Budget.dll
```

## Check the DLL that will ship

A job runner cached an older build. Its [private calculation](StaleGuard.zcs) is identical to the repair. Its public `GrantChecked` rejects a zero-cost preview. Reproduce the mix-up with a DLL from your own build. The second command should exit with status 1.

```sh
p=examples/AgentWorkflow
mkdir -p artifacts/attempt
./zephyr build "$p/StaleGuard.zcs" --all --il -o artifacts/attempt/Stale.dll
./zephyr verify "$p/Repair.zcs" --all --il --lock "$p/contracts.lock.json" \
  --binary artifacts/attempt/Stale.dll --json
```

Inspect `ZPH4003`. The witness has `requested == 0`, an input the reviewed contract allows. Checking just the private method would miss this failure. Rebuild from the repaired source and inspect both hashes in the resulting report. The private `cilSha256` matches the older build. The public `guardSha256` differs.

```sh
./zephyr build "$p/Repair.zcs" --all --il --lock "$p/contracts.lock.json" \
  -o artifacts/attempt/Release.dll --json
./zephyr verify "$p/Repair.zcs" --all --il --lock "$p/contracts.lock.json" \
  --binary artifacts/attempt/Release.dll --json
```

Use the full DLL digest from the evidence when identifying build outputs. These two instruction hashes alone exclude other methods and referenced metadata. Only supply trusted build outputs to the [metadata reader](../../docs/verification.md#checked-managed-entry-points).

## Reviewer checks

`Weakened.zcs` illustrates a patch that changes the goal. It verifies on its own but fails under the original lock. `Repair.zcs` is a complete passing answer. For a separate example where a valid contract leaves behavior unspecified, compare the revisions in [AgentRefactor](../AgentRefactor).

An automated check should obtain its originals from the protected base revision. A checked-in lock that the candidate may rewrite is useful for review but cannot independently enforce the policy.
