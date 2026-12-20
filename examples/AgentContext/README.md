# Remove stale tool output from an agent's context

An agent host keeps three UTF-8 messages in a reusable byte array. A tool result is obsolete. The host wants to drop it without moving the system message or dropping the approval that follows. A shorter logical length by itself leaves old bytes in the array.

The [host](Program.cs) supplies complete message boundaries and calls two generated entry points. The [verified code](Policy/ContextWindow.zcs) owns the byte operations.

* `DropChecked` checks the input lengths and removal interval. The kernel copies the remaining messages toward the front, clears the vacated bytes and returns the new length. The prefix before the removed message and storage beyond the old logical end must be unchanged.
* `TryAppendChecked` checks the current length. It appends a whole message or returns −1 without altering the array. The input can overlap the destination. `old(message)` refers to the original bytes.

For example, dropping `cd` from `abcdef` leaves `abef` followed by two zero bytes. Neither kernel allocates. Invalid boundary calls throw before the kernel runs.

## Run the host

From the repository root, run the host and verify the policy against the [reviewed contract](contracts.lock.json).

```sh
p=examples/AgentContext
dotnet run --project "$p" -c Release
./zephyr verify "$p/Policy" --all --checked --il --lock "$p/contracts.lock.json"
```

The host checks every valid removal and every append from the same backing array for capacities 0 through 16 inclusive. It compares results with a separate copy of the original bytes and exercises five invalid requests. Zephyr checks the symbolic lengths, including windows larger than these examples, and the CIL in the actual assembly.

## Catch a plausible cleanup

An agent decides to skip clearing the unused part of the array because the caller already has the new length. Try the change on a copy.

```sh
out=artifacts/agent-context
mkdir -p "$out"
sed '/storage.AsSpan(remaining\.\.used).Clear();/d' "$p/Policy/ContextWindow.zcs" > "$out/NoClear.zcs"
./zephyr verify "$out/NoClear.zcs" --all --checked --il --lock "$p/contracts.lock.json" --format agent
```

The final command exits with status 1 and `ZPH2001`. In one counterexample, `used = count = 1` and `start = 0`. The new length is zero, yet the first byte remains nonzero. The reported `$index` is relative to the vacated slice. Restoring `Clear()` repairs the implementation without a contract change. Replacing `storage.AsSpan(remaining..used)` with `storage[remaining..used]` would allocate a copy and leave the original bytes in place.

## Check a separate proof

After the repository build, run these commands on the original files.

```sh
./zephyr build "$p/Policy" --all --checked --il --lock "$p/contracts.lock.json" \
  -o "$out/Window.dll" --evidence "$out/window.proof.json" --certificate "$out/window.rup.json"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
  "$out/window.proof.json" "$out/window.rup.json" \
  --binary "$out/Window.dll" --lock "$p/contracts.lock.json"
```

The proof concerns these byte ranges at method exit. The host still decides which messages can be removed, whether the split respects UTF-8 boundaries and how other copies of the messages are handled. The array must stay valid throughout the call. Concurrent access or physical erasure of other copies is outside the [model](../../docs/verification.md).
