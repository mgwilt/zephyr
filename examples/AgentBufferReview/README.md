# Review a transcript-masking patch

A logging host supplies a byte buffer and the number of bytes to mask. Downstream tools expect `*` in each masked position. An agent can change the order of writes, skip unnecessary stores or replace the loop with a bulk operation. It must preserve the count and every observable byte.

The [reviewed contract](contracts.lock.json) restricts writes to the requested prefix and requires normal completion, no modeled allocation and the correct count. It leaves the replacement byte unspecified. Keep the [original implementation](Reference.zcs) alongside the lock so a reviewer can check that choice too.

## Identify a change the lock permits

Run these commands from the repository root. The first succeeds. The second should exit with code 1.

```sh
p=examples/AgentBufferReview
./zephyr verify "$p/ChangedMarker.zcs" --all --il --lock "$p/contracts.lock.json"
./zephyr compare "$p/Reference.zcs" "$p/ChangedMarker.zcs" --all --format agent
```

[ChangedMarker](ChangedMarker.zcs) writes `?`. Read `diagnostics[0].counterexample` for `ZPH4002`. At the reported `$index`, `$sourceElement` is 42 (`*`) and `$cilElement` is 63 (`?`). A one-byte message with `count = 1` is enough to see the difference.

## Try three valid proposals

```sh
p=examples/AgentBufferReview
for candidate in SkipUnchanged Fill Reverse; do
    ./zephyr compare "$p/Reference.zcs" "$p/$candidate.zcs" --all --checked --lock "$p/contracts.lock.json"
done
```

| Proposal | What the proof uses |
| --- | --- |
| [SkipUnchanged](SkipUnchanged.zcs) | At an arbitrary iteration, skipping the store when the byte is already `*` leaves the same memory. |
| [Fill](Fill.zcs) | The reference terminates with `i == count` and `AllEqual(message[..i], (byte)'*')`. The bulk operation agrees at every caller address, including the suffix. |
| [Reverse](Reverse.zcs) | The candidate proves `AllEqual(message[end..count], (byte)'*')` and decreases `end` to zero. Both traversals cover the same prefix, even though their intermediate buffers differ. |

The verifier checks each proposal's CIL against its own source. When the two loop structures differ, `compare` can relate the exits of two verified `[Total]` methods on the same inputs. For `count = 0` the masked region is empty. For `count = message.Length` there is no remaining suffix.

Try removing the `AllEqual` invariant from a copy of `Reverse.zcs`. The lock still passes. The comparison can fail because the loop proof permits arbitrary bytes in the prefix on exit. That witness can describe an unreachable state. Restore the invariant and change both occurrences of `'*'` to `'#'`. Now the invariant is true, but `$sourceElement` is 42 and `$candidateElement` is 35 on a real input.

## Hand off the reverse traversal

After a Release build, a reviewer can replay the comparison and check the certificate against the exact DLL and lock.

```sh
p=examples/AgentBufferReview
out=artifacts/reports/reverse-review
mkdir -p "$out"
./zephyr compare "$p/Reference.zcs" "$p/Reverse.zcs" --all --checked \
    --lock "$p/contracts.lock.json" -o "$out/Mask.dll" \
    --evidence "$out/review.json" --certificate "$out/review.rup.json"
./zephyr replay --compare "$p/Reference.zcs" "$p/Reverse.zcs" --all --checked \
    --lock "$p/contracts.lock.json" --binary "$out/Mask.dll" \
    --evidence "$out/review.json" --certificate "$out/review.rup.json"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
    "$out/review.json" "$out/review.rup.json" --binary "$out/Mask.dll" --lock "$p/contracts.lock.json"
```

The [MCP client](../AgentClient/Program.cs) runs five proposals, including both changed markers, and requests Linux Arm64 and x64 digests for the three accepted versions. Run `dotnet run --project examples/AgentClient -c Release --no-build` after building the solution.

A stronger API could declare `ensures AllEqual(message[..count], (byte)'*');` after a separate review. The host still decides which bytes contain private data. None of these proofs establishes a speedup or the removal of other copies.
