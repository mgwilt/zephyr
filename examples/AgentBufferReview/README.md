# Review a transcript-masking patch

A host hands the logging layer a byte buffer and the length of a prefix to mask. Downstream tools depend on `*` as the replacement byte. Ask an agent to avoid rewriting positions already containing that marker, while preserving the original output for every valid input.

The [reference](Reference.zcs) permits writes only inside the requested prefix. It promises the number of bytes processed, normal completion, and no modeled allocations. It deliberately leaves the replacement byte unspecified. This exercise shows why passing an existing contract can still miss a regression.

Run these commands individually from the repository root.

```sh
p=examples/AgentBufferReview
./zephyr verify "$p/ChangedMarker.zcs" --all --il
./zephyr compare "$p/Reference.zcs" "$p/ChangedMarker.zcs" --all --json
./zephyr compare "$p/Reference.zcs" "$p/SkipUnchanged.zcs" --all
./zephyr compare "$p/Reference.zcs" "$p/Fill.zcs" --all --checked
```

1. [ChangedMarker](ChangedMarker.zcs) passes its own source and CIL checks. It still writes within the requested region and returns the same count.
2. The second command exits with code 1 and diagnostic `ZPH4002`. Read `diagnostics[0].counterexample`. For an index inside the mask, `$sourceElement` is 42 (`*`) and `$cilElement` is 63 (`?`).
3. [SkipUnchanged](SkipUnchanged.zcs) passes comparison. If the byte is already `*`, the omitted store leaves the same contents. Zephyr checks the loop state after an arbitrary iteration, including both paths through the conditional. The comparison does not establish a performance improvement.

4. [Fill](Fill.zcs) uses one span operation. The original loop terminates, and its invariant says that the first `i` bytes contain `*`. On exit `i == count`. The checker uses both facts to compare the final buffers at an arbitrary address, including the suffix. The agent can change how the masking is implemented while keeping every observable byte the same.

Try removing just the `invariant` line from a copy of the reference. The public promises still hold. The comparison with `Fill` now fails because the verifier knows which bytes the loop might have written and has lost the fact that they all contain `*`. A counterexample in this experiment can describe a state admitted by the incomplete invariant. It need not reproduce on actual input.

The [MCP client](../AgentClient/Program.cs) runs all three reviews and asks for native builds of the two accepted patches. Run `dotnet run --project examples/AgentClient -c Release --no-build` after building the solution.

For a stronger API, a reviewer could add `ensures AllEqual(message[..count], (byte)'*');` to the method declaration. That change deserves separate review and an updated lock. The host still decides which bytes require masking. The example makes no claim about discovering sensitive information or erasing other copies of the transcript.
