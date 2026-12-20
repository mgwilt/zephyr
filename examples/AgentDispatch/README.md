# Keep an agent within its granted permissions

A host receives a batch of tool requests. The host owns the grant, the reviewed revision and the current revision. The agent supplies a tool number. [Dispatch.zcs](Policy/Dispatch.zcs) separates permission to request a publication from permission to run it.

| Input | Expected decision |
| --- | --- |
| Inspect with `Read` | Allow |
| Apply a patch without `Edit` | Deny |
| Publish with `Publish` | Review |
| Any tool with an unknown grant bit | Deny |
| An unrecognized tool number | Deny |
| Complete a review after the revision changes | Deny |
| Complete an approved review at the current revision | Allow |

`Plan` returns a status and an automatic execution flag together. Zephyr proves that a publish request can never turn that flag on. `Ready` accepts a nonempty batch only if **every** status is `Allow`. The host must bind review results to the correct request and use a revision identifier that changes when the approved content changes. The example never invokes a tool or contacts a service.

## Run the host

```sh
dotnet run --project examples/AgentDispatch -c Release
```

The [managed host](Program.cs) checks 2,048 combinations of tool numbers and permission bytes, then tries all 256 signed verdict bytes. Only `Review` may enter `CompleteChecked`. A different input throws `ArgumentException` at the generated guard. The proof quantifies over the entire input domain, including unnamed values that these host checks do not enumerate.

## Review an agent's patch

```sh
p=examples/AgentDispatch
./zephyr verify "$p/Policy" --lock "$p/contracts.lock.json" --all --il
./zephyr verify examples/Counterexamples/UnknownVerdict.zcs --json
```

The second command intentionally fails. The [broken proposal](../Counterexamples/UnknownVerdict.zcs) approves any status other than `Denied`. One witness is `status = 0`, a valid signed byte with no agreed meaning. Require positive approval to fix it.

Changing the wire number of `Publish` from 4 to 8 in a copy of the policy is another useful exercise. The edited implementation still agrees with its own contracts. Checking against the [reviewed lock](contracts.lock.json) reports `ZPH3001`, because the declaration of `Permission` changed. An agent cannot quietly reinterpret a grant under that lock.

## Replace branches with a lookup table

An agent proposes [a table-driven implementation](table.patch) of `Decide`. The tool number comes from outside the host. Verify the bounds check before trusting it as an array index. The [fixed spans](../../docs/language.md#fixed-span-literals) preserve the method's `NoAlloc` guarantee.

Run the [review script](review.sh) after building the repository.

```sh
./examples/AgentDispatch/review.sh
```

The script applies the patch in a new directory under `artifacts` and leaves the original source and lock in place. It also generates a faulty version where the final table entry is `Allow`.

1. Inspect `rejected.json`. For example, `tool = 3` with `grants = 6` requests publication with edit and publish grants. The faulty table returns `1` (`Allow`). The contract requires `2` (`Review`). The publish bit permits requesting review.
2. Inspect `comparison.json`. The repaired table returns `Review` for a permitted publication. `compare` checks the candidate's CIL against the original branches for every input, including negative and unnamed tool numbers.
3. The script builds `Policy.dll` from the repaired version and checks its proof against the DLL and the original contract lock. This certificate covers the candidate's own obligations. Keep the comparison report as separate evidence of equivalence.
4. For each native target, the script checks the candidate object, its managed bindings and the copy of the table lookup inlined into `Plan`. Replay checks the artifact against the source. The independent checker validates the archived obligations against the object, bindings and original lock.

Run [the native tests](../../eng/test-native.sh) to link the proposed implementation into a C host on a supported machine. The [client](../Native/check.c) checks `Decide` and `Plan` against independent branches for every signed 16-bit tool number paired with every permission byte.

The command below builds the original branches. Use `Dispatch.zcs` in the directory printed by the review script in place of `"$p/Policy"` to build the reviewed candidate by hand.

## Produce a native policy

```sh
p=examples/AgentDispatch
./zephyr native "$p/Policy" --target linux-x64 --checked --all --lock "$p/contracts.lock.json" \
  -o artifacts/dispatch.o --bindings artifacts/Dispatch.g.cs \
  --evidence artifacts/dispatch.json --certificate artifacts/dispatch.cert.json
./zephyr replay "$p/Policy" --target linux-x64 --checked --all --lock "$p/contracts.lock.json" \
  --binary artifacts/dispatch.o --bindings artifacts/Dispatch.g.cs \
  --evidence artifacts/dispatch.json --certificate artifacts/dispatch.cert.json
```

The C header uses `int16_t` for `Tool`, `uint8_t` for `Permission` and `int8_t` for `Verdict`. The [C client](../Native/check.c) checks the individual and paired results. The [generated C# client](../NativeClient/Program.cs) uses the corresponding types under `Zephyr.Generated.NativeEnums`. See [native enum mapping](../../docs/native.md#enum-mapping).
