# Schedule dependent tool calls

An agent wants to retrieve context, review it, run a build and publish a report. Each step depends on the earlier steps. Given 100 tokens and three slots, the estimates `[10, 25, 80, 5]` allow just the first two calls. The build exceeds the remaining budget. Skipping ahead to publish would violate the dependency order.

[Planner.zcs](Policy/Planner.zcs) separates an individual approval from planning a sequence of previously approved calls.

| Method | Promise to a caller |
| --- | --- |
| `Allowed` | The host approved a positive estimate that fits both resources. This definition participates in the review lock. |
| `Reserve` | The decision, debit, balance and free slots describe one consistent transition. Denial preserves the entire pool. |
| `Prefix` | Every estimate in the accepted prefix is positive. Its exact sum equals the charge. The next call, if any, must be blocked by slots, an invalid estimate or the remaining budget. |
| `Settle` | The host reports actual usage within the reservation. Exactly the unused tokens return to the balance. |

## Run the host

From the repository root, run `dotnet run --project examples/AgentDecisions -c Release`. The SDK checks the actual emitted methods against the [contract lock](contracts.lock.json). The ordinary [C# host](Program.cs) uses the generated `ReserveChecked`, `PrefixChecked` and `SettleChecked` entry points. It exercises 10,240 ordered batches including maximum and negative integers, and checks four rejections outside the input domain.

The host owns authentication, approval, the order of dependencies and the atomic update of shared state. The sample never executes a proposed tool. The proof covers the calculation for stable inputs. It cannot establish that a caller supplied an honest estimate or prevent simultaneous reservations.

## Build the same policy for a native host

The [C client](../Native/check.c) and the [managed native client](../NativeClient/Program.cs) both use this policy. Build a Linux x64 object, the accompanying `plan.h`, and a guarded C# binding from the same locked source.

```sh
p=examples/AgentDecisions
./zephyr native "$p/Policy" --all --lock "$p/contracts.lock.json" --target linux-x64 \
  -o artifacts/plan.o --bindings artifacts/Plan.g.cs --evidence artifacts/plan.json \
  --certificate artifacts/plan.cert.json
./zephyr replay "$p/Policy" --all --lock "$p/contracts.lock.json" --target linux-x64 \
  --binary artifacts/plan.o --bindings artifacts/Plan.g.cs --evidence artifacts/plan.json \
  --certificate artifacts/plan.cert.json
```

The [native ABI](../../docs/native.md#tuple-layout) gives a C host the decision and all three resource fields in a single return value. The header documents the required inputs. The managed client can still use `var (run, charge, tokens, slots) = NativeMethods.AgentDecisions_Planner_Reserve((100, 3), (true, 25));`. It throws before entering the native implementation if either resource is negative.

## Review a patch

```sh
p=examples/AgentDecisions
./zephyr verify "$p/Policy" --all --il --lock "$p/contracts.lock.json" --evidence artifacts/decisions.json
./zephyr replay "$p/Policy" --all --il --lock "$p/contracts.lock.json" --evidence artifacts/decisions.json
```

Try `./zephyr verify examples/Counterexamples/DeniedCharge.zcs --json`. The [broken proposal](../Counterexamples/DeniedCharge.zcs) keeps the approval bit correct while charging an unapproved request. Inspect `call.Approved`, `call.Estimate`, `$result.Run` and `$result.Charge` in the counterexample. An agent can reproduce the failure without access to a live tool or a billing system.
