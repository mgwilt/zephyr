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
