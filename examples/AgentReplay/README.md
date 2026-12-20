# Reconcile tool receipts after a reconnect

An agent loses its connection after submitting a tool request. Before it retries a tool with side effects, the host reads a durable log. [ReceiptLog.zcs](ReceiptLog.zcs) verifies three checks the host can use on a consistent snapshot.

| Question | Kernel | Example |
| --- | --- | --- |
| Did the transport repeat or reorder a sequence number? | `OutOfOrder` finds an adjacent pair that fails strict increase. Gaps are allowed. | `[4, 7, 7]` fails at the last entry. Empty and single-entry logs pass. |
| How much of my history is confirmed? | `Agreed` returns the length of the longest common prefix of receipt IDs. | For `[41, 92, 54]` and `[41, 92]` the result is 2. Neither side disputes a shared entry. |
| Was this request already accounted for? | `First` returns the earliest matching request ID's position, or `-1` for absence. | Searching `[41, 92, 41]` for 41 returns 0. |

Keep the three columns of the log distinct. A sequence number orders deliveries. A receipt ID identifies a recorded outcome. A request ID correlates attempts at the same operation. If the agreed length is less than **both** lengths, stop and reconcile the conflicting entries. A matching prefix alone does not establish equality. A missing receipt cannot establish that a remote operation never ran. Authentication, durability, idempotency and the decision to retry stay with the host.

## Reproduce a duplicate that a patch misses

Run from the repository root. The first command changes only the executable comparison. The [contract lock](contracts.lock.json) keeps the original policy in force.

```sh
p=examples/AgentReplay
out=artifacts/agent-replay
mkdir -p "$out"
sed 's/if (sequence\[i\] <=/if (sequence[i] </' "$p/ReceiptLog.zcs" > "$out/Candidate.zcs"
./zephyr verify "$out/Candidate.zcs" --all --il --checked --lock "$p/contracts.lock.json" --format agent
```

Expect exit 1 and `ZPH2009`. The witness has two equal entries and `$index` is 1. The loop advanced even though the next entry was a duplicate. Restore `<=` in the implementation. Weakening the guarantee would invalidate the lock. The [integration test](../../tests/Zephyr.IntegrationTests/ExampleTests.cs) exercises this edit and repair.

## Check the reviewed version

```sh
p=examples/AgentReplay
out=artifacts/agent-replay
mkdir -p "$out"
./zephyr verify "$p" --all --il --checked --lock "$p/contracts.lock.json"
./zephyr native "$p" --all --checked --target linux-x64 --lock "$p/contracts.lock.json" \
  -o "$out/log.o" --bindings "$out/Log.g.cs" \
  --evidence "$out/log.proof.json" --certificate "$out/log.cert.json"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
  "$out/log.proof.json" "$out/log.cert.json" --binary "$out/log.o" \
  --bindings "$out/Log.g.cs" --lock "$p/contracts.lock.json"
```

The search contract uses [`exists`](../../docs/language.md#quantified-expressions) for membership and `forall` for the absence of earlier matches. The comparison uses two explicit views so the index can reach the shorter length without assuming equal lengths. These predicates disappear from the executable. The [native test](../Native/check.c) exercises the compiled functions with duplicates, truncation, changed receipts and unsigned IDs across the high bit.
