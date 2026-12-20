# Review a patch that throws after writing an audit record

A host keeps three integers in a buffer. They identify the revision queued for application, the status of the most recent attempt and its file count. Before calling `Stage` the host classifies the paths, counts the files and chooses the maximum. It must prevent concurrent changes to that record. This sample computes an in-memory decision only.

| Proposal | Outcome | Queued revision | Status |
| --- | --- | --- | --- |
| Includes a protected path | `InvalidOperationException` | Unchanged | −1 |
| Touches too many files without a protected path | `ArgumentOutOfRangeException` | Unchanged | −2 |
| Fits the limit and touches no protected paths | Returns the proposed revision | Updated | 1 |

In [Reference.zcs](Reference.zcs) the normal `ensures` clauses apply when the method returns. The two `ensures on throw` clauses protect the queued revision on each exact failure path. The write permission still applies when a call fails.

## Verify the reviewed policy

```sh
p=examples/AgentAudit
./zephyr verify "$p/Reference.zcs" --all --il --lock "$p/contracts.lock.json" \
  --evidence artifacts/audit.json --certificate artifacts/audit.cert.json
./zephyr replay "$p/Reference.zcs" --all --il --lock "$p/contracts.lock.json" \
  --evidence artifacts/audit.json --certificate artifacts/audit.cert.json
```

## Diagnose two agent edits

1. Run `./zephyr verify examples/Counterexamples/PartialPatch.zcs --json`. This [simplified bug](../Counterexamples/PartialPatch.zcs) changes the queued revision before checking approval. `ZPH2020` points at the throw and links to the promise it breaks. Move the write after the approval check.
2. In [LostCount.zcs](LostCount.zcs) an agent moves the file count update below the validation checks. The lock leaves the rejected count unspecified. Both versions individually verify against it. The last command below must fail because the unmodified revision recorded the count even on failure.

```sh
p=examples/AgentAudit
./zephyr verify "$p/LostCount.zcs" --all --il --lock "$p/contracts.lock.json"
./zephyr compare "$p/Reference.zcs" "$p/LostCount.zcs" --all --lock "$p/contracts.lock.json" --json
```

Read `$index`, `$sourceElement` and `$cilElement` in `ZPH4002`. At index 2 the original value after the call equals `files`. The candidate leaves the previous count in place. A maintainer who wants to guarantee this behavior for future implementations can add `record[2] == files` to both exceptional guarantees and review the stronger specification with [refine](../../docs/agents.md#review-intentional-contract-changes).
