# Reorder four approved steps without losing work

An agent may choose the order of four **independent** steps. A supervisor supplies the approved slots. The agent sends one byte, with two bits per slot, least significant pair first. The agent can name positions only. The host decides which work is approved and whether reordering is safe.

The [policy](Policy/Dispatch.zcs) accepts a proposal exactly when all four positions occur. Steps can have the same tool ID. Checking distinct IDs would reject legitimate work. On success, the first four output bytes must match the selected **original** input bytes. The rest of the output stays unchanged. On refusal the entire output stays unchanged.

| Order | Positions | Result for `[4, 5, 6, 7]` |
| --- | --- | --- |
| `0xE4` | 0, 1, 2, 3 | Accept and write `[4, 5, 6, 7]` |
| `0x1B` | 3, 2, 1, 0 | Accept and write `[7, 6, 5, 4]` |
| `0xA4` | 0, 1, 2, 2 | Reject because slot 3 was dropped |

## Try a risky optimization

Ask a coding agent to remove the temporary buffer without changing the [reviewed contract](contracts.lock.json) or requiring separate input and output. Run the review from the repo root after a Release build.

```sh
./examples/AgentBatch/review.sh
```

The script creates four proposals in a fresh directory under `artifacts`. Each must fail with `ZPH2001`. The JSON files use the [agent format](../../docs/agents.md).

| Report | Rejected edit | Evidence to inspect |
| --- | --- | --- |
| `Direct.json` | Read and store one slot at a time | Compare `approved.Start` and `output.Start` to see which input gets overwritten |
| `Duplicate.json` | Skip one pairwise test | Decode `order` and check which two positions repeat |
| `Partial.json` | Clear the first output byte on rejection | Check `$result`, `$index`, `$left` and `$right` |
| `Repeat.json` | Write the first item again at the end | Compare the last requested item with the first |

Try the reverse order on `[4, 5, 6, 7, 8, 9]` with input starting at 0 and output starting at 1. A direct implementation writes 7 over 5. When it later reads slot 1 it sees 7. The correct queue is `[4, 7, 6, 5, 4, 9]`. The [integration test](../../tests/Zephyr.IntegrationTests/ExampleTests.cs) reconstructs the failing queue from the witness it actually receives.

## Verify the implementation

The accepted implementation compares all six pairs of positions. Its contract uses a different test. The union of the selected bits has to cover all four slots. It reads every selected byte into a [fixed local span](../../docs/native.md#fixed-local-buffers) before the first store to caller memory.

The script compiles the reviewed source, replays the proof against the emitted object and generated bindings, and runs the standalone certificate checker. It defaults to `linux-x64`. Pass `linux-arm64` or `osx-arm64` as the first argument to check another target.

The [C client](../Native/check.c) tries all 256 proposals at every input and output position in an eight-byte queue against both page boundaries. Exactly 24 orders pass at each placement. The [.NET client](../NativeClient/Program.cs) also checks the generated guards. An input length other than four or fewer than four output slots violates the precondition. Direct C callers must enforce these extent checks themselves.

The guarantee is about the final buffer for a single call with stable input. Concurrent observers need synchronization. The host still owns authorization, dependency checks and execution of the selected jobs.
