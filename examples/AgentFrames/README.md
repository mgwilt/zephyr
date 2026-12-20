# Review an agent command before logging it

The host receives exactly one transport message. It needs to route a read or queue a proposal for human review. A log can record the public tool number and the size of the proposal. The rest of the payload is private.

| Input bytes | Route | Meaning |
| --- | --- | --- |
| `[1, 1, id, 10]` | `Read` | Read object `id`, which must be nonzero |
| `[1, 2, n, .. body, 10]` | `Review` | Queue exactly `n` body bytes, from 1 to 255 inclusive |
| Anything else | `Reject` | Unknown version, operation, incorrect count, missing terminator or malformed request |

The first byte of a proposal body is the public tool number. A byte with value 10 inside the body is data. The last byte of the message must be 10. For example, `[1, 2, 4, 7, 65, 10, 66, 10]` is a proposal for tool 7. Its four audit bytes are `[7, 42, 42, 42]`.

[Commands.Classify](Policy/Commands.zcs) receives a `ReadOnlySpan<byte>`. Its list pattern captures a view without allocating. The postconditions describe the complete accepted language in terms of lengths and indexed bytes. Even an unnamed enum value is excluded.

[Audit.Preview](Managed/Audit.zcs) takes an array. Here `.. var body` creates a detached copy. The method caps the length **before** matching to bound the size of that copy. It masks bytes after the tool number and copies the preview into a disjoint output span. The proof compares the preview with the bytes at method entry, preserves the original request and leaves the output after the returned count untouched. A null request, invalid frame or short destination returns zero. The generated `PreviewChecked` rejects overlapping storage.

## Reproduce a review finding

A coding agent proposes accepting messages with padding. The change from `==` to `>=` allows an undeclared suffix. Use the checked-in [contract lock](contracts.lock.json) for both revisions. Run from the repository root after `./build.sh`.

```sh
p=examples/AgentFrames
out=artifacts/agent-frames
mkdir -p "$out"
sed 's/body.Length == size/body.Length >= size/' "$p/Policy/Commands.zcs" > "$out/Candidate.zcs"
./zephyr verify "$out/Candidate.zcs" "$p/Managed" --all --checked --il \
  --lock "$p/contracts.lock.json" --format agent
```

Expect exit 1 and `ZPH2001`. Subtract four from `request.Length` to get the actual body size. It exceeds `request[2]` even though the result is `2` (`Review`). A small example is `[1, 2, 1, 7, 8, 10]`. Only one byte was declared, yet both 7 and 8 would enter the queue. Restore the exact length check. If padding is required, the protocol and the approval procedure need a separate review.

## Check the fixed code and the shipping assembly

The [host](Program.cs) exercises all 256 possible declarations against each body length from 0 to 256, including one beyond the maximum. It checks the actual audit bytes and tries to use the request as the audit buffer.

```sh
p=examples/AgentFrames
out=artifacts/agent-frames
dll=artifacts/bin/AgentFrames/release/AgentFrames.dll
mkdir -p "$out"
dotnet "$dll"
./zephyr verify "$p/Policy" "$p/Managed" --all --checked --il --binary "$dll" \
  --lock "$p/contracts.lock.json" --evidence "$out/frames.json" --certificate "$out/frames.cert.json"
./zephyr replay "$p/Policy" "$p/Managed" --all --checked --il --binary "$dll" \
  --lock "$p/contracts.lock.json" --evidence "$out/frames.json" --certificate "$out/frames.cert.json"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
  "$out/frames.json" "$out/frames.cert.json" --binary "$dll" --lock "$p/contracts.lock.json"
```

The independent checker validates the archived formulas and file digests. Review the extraction and the specifications separately. The native build also checks the span classifier on Arm64 and x64. Its [C client](../Native/check.c) places the end of each request against an inaccessible memory page.

Routing provides no authority to read or apply anything. The host authenticates the request, checks object permissions, validates the tool number, obtains approval and keeps the original bytes stable. It must write only the returned preview length to the log. Treating a tool number as public is a protocol decision. Changing its meaning requires reviewing the logging policy as well.
