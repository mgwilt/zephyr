# Insert a priority job into a shared queue

Each occupied byte identifies the worker for one pending job. A supervisor can put a high-priority job first, locate the last job assigned to a worker and clear unused slots before sharing a snapshot. The host owns the queue and tracks the occupied length separately. Worker zero is valid, so the scheduler must search only the occupied prefix.

Give an agent the [loop implementation](Policy/Pending.zcs) and [reviewed lock](contracts.lock.json). Ask it to replace the three loops with span operations. Preserve the order of existing jobs, return the latest occurrence of a worker, and leave bytes outside each write set alone. The [bulk proposal](Bulk/Pending.zcs) uses `CopyTo`, `LastIndexOf` and `Clear`.

## Walk an example by hand

The queue has five slots. Three are in use. The last two still contain bytes from a previous batch.

| Operation | Storage after the call | Result |
| --- | --- | --- |
| Start | `[2, 5, 2, 103, 104]` | Three pending jobs |
| Prepend worker 5 | `[5, 2, 5, 2, 104]` | Four pending jobs |
| Find worker 5 in the first four slots | `[5, 2, 5, 2, 104]` | Index 2 |
| Find worker 104 in those slots | `[5, 2, 5, 2, 104]` | No match, `-1` |
| Keep the first two slots and retire the rest | `[5, 2, 0, 0, 0]` | Two jobs retained |

A forward copy from `queue[..3]` to `queue[1..]` would overwrite the 5 before reading it. Starting at the last byte preserves the unread prefix. The proof checks both the copy of the completed suffix and preservation of every byte still needed. The same reasoning applies at every legal length, including an empty queue with one free slot.

## Review proposed edits

Run from the repository root after a Release build.

```sh
./examples/AgentOutbox/review.sh
```

The script writes its proposals and reports under a fresh `artifacts/agent-outbox.*` directory. It leaves the original sources and lock intact.

| Edit | Expected diagnostic | Reason |
| --- | --- | --- |
| Copy forward | `ZPH2009` | A store can change the next source byte. |
| Skip index zero | `ZPH2001` | The original first byte can be lost. |
| Prepend zero for every worker | `ZPH2001` | The head must equal the requested worker. |
| Return the first match | `ZPH2001` | A second occurrence can follow the returned index. |
| Clear all slots | `ZPH2011` | The live prefix is outside the write set. |

A failing induction step can describe a loop state that no concrete run reaches. Use the five-byte example to reproduce the aliasing error. For the duplicate search, inspect `$result` and the later `$index` in `First.json`.

The script then certifies the bulk proposal and a rollback to the loops. Each direction has its own candidate DLL, evidence and certificate. Use `--checked` consistently because the lock includes the meaning of arithmetic in the contract.

```sh
p=examples/AgentOutbox
./zephyr compare "$p/Policy" "$p/Bulk" --all --checked --lock "$p/contracts.lock.json"
./zephyr compare "$p/Bulk" "$p/Policy" --all --checked --lock "$p/contracts.lock.json"
```

The [managed client](../NativeClient/Program.cs) checks every worker byte and rejects a full queue before entering native code. The [C client](../Native/check.c) compares the emitted functions with `memmove` and an independent search at both ends of a protected page. Direct C callers must supply valid spans and establish the length bounds. The host still owns synchronization, job authorization and the decision about which slots to retire.
