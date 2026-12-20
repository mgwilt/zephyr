# Let an agent change batching safely

The [host](Program.cs) accepts token estimates and advances through a queue. The [policy](Policy/Budget.zcs) uses three named refinements. `Tokens` bounds requests. `Within<budget>` relates a charge to the live allowance. `Window<start, queue.Length>` states that a proposed batch fits what is left. The CLR representation of each is `int`.

Run from the repository root.

```sh
dotnet run --project examples/AgentAllowance -c Release
p=examples/AgentAllowance
out=artifacts/allowance
mkdir -p "$out"
./zephyr lower "$p/Policy/Budget.zcs" -o "$out/Budget.cs"
./zephyr verify "$p/Policy" --all --lock "$p/contracts.lock.json" --target linux-x64 \
  --evidence "$out/evidence.json" --certificate "$out/certificate.json"
./zephyr replay "$p/Policy" --all --lock "$p/contracts.lock.json" --target linux-x64 \
  --evidence "$out/evidence.json" --certificate "$out/certificate.json"
```

The host checks 19,074 small windows, five rejected requests and a few grant examples. The verifier separately proves the contracts across the modeled input ranges. Look at `Remaining` in the lowered file. The same rule appears as an input requirement, a result guarantee and a condition on a local. In ordinary C# use the generated `RemainingChecked`, `GrantChecked` and `NextChecked` methods. The boundary guards reject out-of-range input.

## Give the agent a choice

A latency-sensitive worker may prefer one request per turn. Ask the agent to change only `Take`. Preserve progress when slots and items are available. Keep the reviewed lock in the host's control. The following patch passes verification. The final command intentionally fails with `ZPH4002` because the chosen batch can differ from the original.

```sh
sed 's/Math.Min(slots, queue.Length - start)/slots == 0 || start == queue.Length ? 0 : 1/' \
  "$p/Policy/Budget.zcs" > "$out/Single.zcs"
./zephyr verify "$out/Single.zcs" --il --all --lock "$p/contracts.lock.json"
./zephyr compare "$p/Policy" "$out/Single.zcs" --all --lock "$p/contracts.lock.json"
```

`Next` uses the return bound to prove that `checked(start + Take(...))` fits and yields a legal slice end. Its proof survives this change. A host test that specifically expects full batches, such as this sample's throughput check, would still need review. If batch size is a requirement, make it explicit in a postcondition.

## Diagnose a bad update

```sh
sed 's/left -= spent;/left += spent;/' "$p/Policy/Budget.zcs" > "$out/Broken.zcs"
./zephyr verify "$out/Broken.zcs" --all --lock "$p/contracts.lock.json" --json
./zephyr verify examples/Counterexamples/ShrunkBudget.zcs --json
```

Both commands return 1. Inspect `ZPH2019` first. In the first patch `$local.left` exceeds the original budget. The dependent method `Grant` then reports `ZPH1008`. In [ShrunkBudget](../Counterexamples/ShrunkBudget.zcs), the reservation stays at one token while the budget falls to zero. The diagnostic links the update back to `Within<budget>` in the signature. Correct the update and recheck with the original lock.
