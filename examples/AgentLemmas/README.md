# Prove the dispatch budget once

A planner reserves credits for tool calls. Each dispatch costs one credit plus its quoted price in the range 0–255. It needs two policies, one for a single attempt and one that reserves a second attempt for every call.

[Reservations.zcs](Reservations.zcs) computes both limits in constant time. The [reviewed contracts](contracts.lock.json) require the precise worst-case amounts and enough credits for the actual quotes. A private `Capacity` lemma proves the variable-size sum by induction. An empty batch costs zero. For a nonempty batch the last dispatch costs at most 256 credits and the prefix is strictly shorter.

```sh
p=examples/AgentLemmas
./zephyr verify "$p" --all --lock "$p/contracts.lock.json" --target linux-x64 \
  --report artifacts/capacity.json --evidence artifacts/capacity.proof.json -v
./zephyr replay "$p" --all --lock "$p/contracts.lock.json" --target linux-x64 \
  --evidence artifacts/capacity.proof.json
```

In the report, look for two native symbols and three method reports. Both executable methods list `Capacity` as a dependency. The third report contains the proof obligations with `layer` equal to `lemma` and no machine-code digest. The helper calls, argument evaluation, recursion and indexing are absent from both compiled callers. Roslyn can retain a private method declaration in a managed DLL.

## An exercise for a coding agent

Give the agent a copy of the source and keep the lock in a separate review directory. Ask it to share the inductive argument between the two policies and hold both contracts fixed. To see the failure mode, use a fresh working file with the recursive call changed to pass the whole batch.

```sh
mkdir -p artifacts
sed 's/prove Capacity(quotes\[\.\.\^1\]);/prove Capacity(quotes);/' \
  "$p/Reservations.zcs" > artifacts/NoProgress.zcs
./zephyr verify artifacts/NoProgress.zcs --lock "$p/contracts.lock.json" --all --json
```

Expect exit code 1. `ZPH2010` reports that the recursive argument need not decrease. `ZPH1008` invalidates both callers. The fix is to pass `quotes[..^1]` after checking that the span is nonempty. The lock stays unchanged. A new or modified proof helper always needs its own proof, even when the caller has a cached result.
