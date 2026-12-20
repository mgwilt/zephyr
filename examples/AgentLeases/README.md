# Prevent a late result from charging a retry

Worker 37 starts a job, times out and gets a fresh approval. Both attempts have the same worker identity. When the first success finally arrives, the scheduler must ignore it. This example gives the host a [lease record](Policy/Work.zcs) and four generated methods for making decisions.

| Call | Rule |
| --- | --- |
| `ClaimChecked` | A waiting job needs approval, a nonzero worker, a matching generation and space in both counters. On acceptance both counters advance. |
| `FinishChecked` | Only the current owner and generation may complete or release a running job. Success sets the charge flag and makes the job terminal. |
| `RetryChecked` | A previously attempted job can retry only while waiting and before either counter saturates. |
| `RestartChecked` | Releasing and reclaiming the job keeps the approved worker and advances the generation. The previous attempt has lost authority. |

`Valid` is a [named refinement](../../docs/language.md#named-refinements) over a `readonly record struct`. It rules out inconsistent state, including a running job without an owner and a charge on a waiting job. The caller checks this at the boundary. The compiler proves that each transition preserves it. An invalid argument to a guard throws `ArgumentException`. An obsolete completion with an otherwise valid lease returns the lease unchanged.

## Exercise the boundaries

```sh
dotnet run --project examples/AgentLeases -c Release
p=examples/AgentLeases
out=artifacts/leases
mkdir -p "$out"
./zephyr verify "$p/Policy" --all --checked --il --lock "$p/contracts.lock.json" -v
```

The [host](Program.cs) checks 648 completion events, five malformed transitions and counter saturation. The `Restart` proof uses the contracts of `Finish` and `Claim`. In the proof-only procedure `RejectLateSuccess` the checker applies `Finish` to an older generation and verifies the entire returned lease is unchanged. There is no runtime replay in `Restart`.

These decisions apply to one job and one transition at a time. A real host authenticates identities, checks that approval applies to this job, atomically compares and updates the stored version, and coordinates charging with durable storage. The proof excludes concurrent writes, distributed transaction failures and authentication.

## Review an agent patch

Ask an agent to simplify `Finish` while keeping the lock fixed. The following faulty edit checks the owner but drops the generation. It intentionally exits with status 1.

```sh
sed 's/if (!Owns(lease, worker, generation))/if (lease.State != Phase.Running || lease.Owner != worker)/' \
  "$p/Policy/Work.zcs" > "$out/Stale.zcs"
./zephyr verify "$out/Stale.zcs" --checked --all --lock "$p/contracts.lock.json" --json
```

Inspect `ZPH2001`. The witness has `worker == lease.Owner` and `generation != lease.Generation`. Compare `lease.State` and `$result.State`. The agent should restore the full ownership check and rerun verification against the same lock. Changing `Owns` itself also changes the reviewed specification. Keep `--checked` to match the project's arithmetic setting.

## Verify the compiled object

```sh
./zephyr native "$p/Policy" --all --checked --target linux-x64 \
  --lock "$p/contracts.lock.json" -o "$out/work.o" --bindings "$out/work.g.cs" \
  --evidence "$out/work.json" --certificate "$out/work.cert.json"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
  "$out/work.json" "$out/work.cert.json" --binary "$out/work.o" \
  --bindings "$out/work.g.cs" --lock "$p/contracts.lock.json"
```

The [native ABI](../../docs/native.md#record-layout) carries five fields and three event arguments. The 16-byte result fits in two registers. [NativeClient](../NativeClient/Program.cs) calls the generated managed wrapper. The [C client](../Native/check.c) checks every exported method against the generated header. The [certificate checker](../../docs/certificates.md) checks the archived formulas. Trust the extraction step separately.
