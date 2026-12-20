# Let an agent redesign a dashboard without exposing request data

A tool host receives a [completion](Policy/Dashboard.zcs) with a request ID, exact byte count, tool number, permission and outcome. An agent can choose the dashboard colors. It could also encode a private fact by choosing one otherwise legal color for request 42 and another for every other request. An ordinary range check accepts both choices.

## Try the host

After `./build.sh`, run these commands from the repository root. The first checks 55,296 combinations covering all 256 tool numbers, each permission and outcome, six request IDs and nine sizes around the band boundaries. The two input records produce identical JSON.

```sh
app=artifacts/bin/AgentTelemetry/release/AgentTelemetry.dll
dotnet "$app"
printf '%s\n' '{"requestId":42,"bytes":1024,"tool":1,"allowed":true,"succeeded":false}' | dotnet "$app" --stdin
printf '%s\n' '{"requestId":0,"bytes":8191,"tool":1,"allowed":true,"succeeded":false}' | dotnet "$app" --stdin
```

```json
{"category":1,"sizeBand":2,"succeeded":false,"color":2}
```

The [ordinary .NET host](Program.cs) reads a single JSON object of up to 4,096 bytes including whitespace. All five fields are required. Unknown or duplicate fields and malformed input produce a fixed error on stderr and exit status 1. Only `Sample` is passed to the output serializer. The caller is responsible for the accuracy of the completion and for supplying a trusted permission decision.

## What can influence the sample?

| Input | Visible information |
| --- | --- |
| Denied request | Category 0, size band 0, success false and color 0 |
| Allowed tool | Category 1 for read, 2 for edit, 3 for every other tool |
| Allowed payload | Band 1 below 1,024 bytes, 2 from 1,024 through 8,191, 3 from 8,192 upward |
| Allowed outcome | One success bit |
| Request ID | No distinction between IDs |

`Project` must return the specified category, band and outcome. Its [result dependency](../../docs/language.md#result-dependencies) covers the *whole* returned record, including the color. Every pair of inputs in one of the 19 public groups must give equal results.

The private `Accent` helper goes further. It gets the full completion, but its return may depend only on `Category(item)`. It must return a color from 1 through 7 for any allowed request. The caller uses this guarantee without seeing the chosen palette. A helper that picks a color according to success would violate its own contract even though `Project` is allowed to report success.

## Review an agent's patch

```sh
./examples/AgentTelemetry/review.sh
```

The [script](review.sh) creates proposals and reports under `artifacts/agent-telemetry.*`. It does not execute the proposed C#.

1. **Leak.** The agent picks color 7 for request 42 and 2 for other read requests. Both are legal colors. `ZPH2021` shows two allowed reads with the same category and different colors. The failed helper prevents publication of `Project` through `ZPH1008`.
2. **Widen.** The agent adds the ID to both observations. Local verification succeeds. The reviewed [lock](contracts.lock.json) rejects both edits with `ZPH3001`. Contract refinement independently rejects the new distinction with `ZPH3009`.
3. **Palette.** Use color 7 for every read. The original lock and refinement checks pass. Exact behavior comparison reports `ZPH4002` because the old palette used 2. For a redesign, changing that value was the assignment.
4. **Check the result.** Compile the approved proposal to a Linux x64 object. Replay verification and check the archived logical obligations against the object, generated C# bindings and contract lock with `zephyr-check`.

In `Leak.json`, compare `item.RequestId` and `$other.item.RequestId`. One is 42. Both `$observation` and `$otherObservation` are 1, but `$result` and `$otherResult` differ. Either execution can appear first. Keep the observation fixed when repairing the implementation.

For the original managed build, the independent check is also available directly.

```sh
p=artifacts/reports/telemetry-Release
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
  "$p.proof.json" "$p.rup.json" --binary artifacts/bin/AgentTelemetry/release/AgentTelemetry.dll \
  --lock examples/AgentTelemetry/contracts.lock.json
```

## Scope

The proof compares returned values for all valid input pairs under the [execution model](../../docs/verification.md#result-dependencies). It does not establish anonymity, hide correlations in the public fields or rule out timing and other side channels. It cannot stop the surrounding application from separately logging the original input. Review the observer, the preconditions, the host boundary and the trustworthiness of the checked build together.
