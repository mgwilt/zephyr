# Review a batch of proposed tool calls

A host resolves recognized tool names to distinct byte IDs. It rejects unknown names, determines which tools are blocked for this run, and checks that single-use approvals belong to the requesting principal and operation. Before dispatch the host also needs to know whether a request names a blocked tool and whether the patch reuses an approval within this batch.

[ToolBatch.zcs](ToolBatch.zcs) has two independently callable checks. Both handle arbitrary lengths, including empty lists.

| Kernel | Contract | Implementation |
| --- | --- | --- |
| `Allows(requests, blocked)` | Every requested tool differs from every blocked tool | Two nested `foreach` loops with early denial |
| `Unique(ids)` | No two distinct positions contain the same approval ID | Scan each pair once, starting at the next position |

The predicate `ForAllPairs` describes the full product of two views. It supports different lengths and views of the same storage. In `Unique`, comparing just the upper triangle suffices because equality is symmetric. Both the inner and outer prefixes need an invariant. Zephyr checks the live counters, current element and store at each transition through the compiled loops.

## A task for a coding agent

Try replacing the duplicate search with adjacent checks. The [counterexample](../Counterexamples/DuplicateApproval.zcs) specifies three entries with unequal neighbors and asks the verifier to establish uniqueness.

```sh
./zephyr verify examples/Counterexamples/DuplicateApproval.zcs --json
```

Expect exit code 1. Inspect `$leftIndex`, `$rightIndex`, `$left` and `$right`. Positions 0 and 2 can hold the same ID. The repaired implementation checks every later position and stops immediately on a duplicate. The [review lock](contracts.lock.json) requires both acceptance and rejection to be correct.

```sh
p=examples/AgentPermissions
./zephyr verify "$p" --all --target linux-x64 --lock "$p/contracts.lock.json" \
  --evidence artifacts/batch.proof.json --certificate artifacts/batch.cert.json
./zephyr replay "$p" --all --target linux-x64 --lock "$p/contracts.lock.json" \
  --evidence artifacts/batch.proof.json --certificate artifacts/batch.cert.json
dotnet run --project examples/NativeClient -c Release
```

The [C client](../Native/check.c) checks the generated machine code against a 256-entry membership table, including overlapping views. These policies do no I/O. Authenticating approvals and enforcing single use across concurrent batches or process restarts remain host responsibilities.
