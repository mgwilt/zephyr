# Let an agent expand a token policy

An orchestrator asks for up to 1,000 tokens at a time. To support longer calls, a maintainer wants to remove the cap without breaking existing callers. The reviewed policy accepts any nonnegative balance. Each grant must fit both the balance and the request.

All four files have the same method body. Each verifies in isolation. Give the review agent [Reviewed.zcs](Reviewed.zcs) and the [lock](contracts.lock.json) from the protected base revision. Ask it to evaluate the proposals individually from the repository root.

```sh
p=examples/AgentUpgrade
./zephyr refine "$p/Reviewed.zcs" "$p/Restricted.zcs" --lock "$p/contracts.lock.json" --all --il --json
./zephyr refine "$p/Reviewed.zcs" "$p/Weakened.zcs" --lock "$p/contracts.lock.json" --all --il --json
./zephyr refine "$p/Reviewed.zcs" "$p/Expanded.zcs" --lock "$p/contracts.lock.json" --all --il -v
```

| Proposal | Expected decision | What to report to the author |
| --- | --- | --- |
| [Restricted](Restricted.zcs) | Reject with `ZPH3003` | A request between 513 and 1,000 was legal before the edit. Report `requested` from the witness. |
| [Weakened](Weakened.zcs) | Reject with `ZPH3004` | The contract permits granting one token with a zero balance. A future body could overspend and still pass. |
| [Expanded](Expanded.zcs) | Accept for review | Requests now cover all nonnegative `int` values. The exact minimum satisfies both original upper bounds. |

A value labeled `$allowedResult` illustrates what the proposed contract permits. Calling `Grant(0, 1)` on any of these implementations still returns zero. The check protects a caller who reasons from promises alone.

The first two commands intentionally exit with status 1. See [AgentClient](../AgentClient/Program.cs) for an automated review using `zephyr_refine`. Review the new domain and its consequences separately before updating a lock. Refinement alone says nothing about a product requirement for requests larger than 1,000.

## Hand off a checked replacement

Run this after `./build.sh`. Keep the old lock and both input revisions for replay.

```sh
p=examples/AgentUpgrade
out=artifacts/upgrade
./zephyr refine "$p/Reviewed.zcs" "$p/Expanded.zcs" --all --lock "$p/contracts.lock.json" \
  -o "$out/Upgrade.dll" --evidence "$out/review.json" --certificate "$out/review.rup.json" \
  --report "$out/changes.json" --format agent
./zephyr replay --refine "$p/Reviewed.zcs" "$p/Expanded.zcs" --all --lock "$p/contracts.lock.json" \
  --binary "$out/Upgrade.dll" --evidence "$out/review.json" --certificate "$out/review.rup.json"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
  "$out/review.json" "$out/review.rup.json" --binary "$out/Upgrade.dll" --lock "$p/contracts.lock.json" --json
```

The reviewer gets `reviewKind` of `refine` and three domain witnesses. Both implementations have valid inputs and the compatibility proof starts from the reviewed domain. Read `methods[0].reviewedChange` in `changes.json` to see exactly which clauses changed. The replacement may differ in behavior where the old contract allowed several outcomes. Use [comparison](../AgentWorkflow/TASK.md) for a behavior-preserving refactor.
