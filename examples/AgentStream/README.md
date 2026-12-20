# Resume a tool output stream

A coding agent reconnects with two acknowledged messages and a third waiting for review. The [C# client](../NativeClient/Program.cs) checks [receipts](../AgentReplay), removes acknowledged bytes from an in-place buffer, masks a token, makes room for a header and appends a line ending. The host supplies the message boundaries and the interval to redact.

[ToolOutput.zcs](ToolOutput.zcs) has five methods with a [reviewed contract lock](contracts.lock.json). All lengths and positions are byte counts relative to the supplied view.

| Call | Required input | Guaranteed result |
| --- | --- | --- |
| `Consume(pending, delivered)` | Pass exactly the occupied window. The delivered count fits. | The original suffix moves to the front. The unused tail is zero. Returns the remaining length. |
| `Mask(frame, start, end)` | `0 <= start <= end <= frame.Length` | Every byte in `[start, end)` becomes `*`. The prefix and suffix are unchanged. |
| `ReserveHeader(frame, size)` | The last `size` bytes are spare capacity. | The original payload moves right, including when the views overlap. The first `size` bytes are zero. |
| `TryAppend(window, used, chunk)` | `used` is between zero and capacity. The chunk may alias the window. | Returns the new length or `-1` on insufficient capacity. Failure preserves every byte. Success writes only the original chunk into the selected window. |
| `AppendReview(window, used)` | `used` is between zero and capacity. | Appends exactly `REVIEW\n` or returns `-1` with every byte unchanged. |

For example, `okoktoken:ABC` becomes `token:ABC` after four acknowledged bytes are removed. Masking bytes 6 through 8 produces `token:***`. After reserving two bytes for the header only two spare bytes remain. Appending `end` fails without a partial write, so the client can append `\r\n` instead.

The host keeps a separate review queue. Appending the marker after `12:` needs ten bytes. With only nine, `AppendReview` returns `-1` and the caller can retry. With ten, the output is `12:REVIEW\n`. The [UTF-8 literal](../../docs/language.md#utf-8-literals) has no terminator in its visible span. The host decides which messages belong on the queue. A marker in untrusted output grants no permission.

Zephyr cannot decide which messages were delivered, whether the last bytes really are spare, where secrets are located or which bytes form complete UTF-8 characters. The host also controls authentication, approval and idempotent retries. Clearing one view makes no guarantee about other copies of a message.

## Review a plausible but incorrect patch

An agent moves the header initialization above the copy. Run from the repository root after `./build.sh`. This changes only the order of the two statements in an artifact.

```sh
p=examples/AgentStream
out=artifacts/agent-stream
mkdir -p "$out"
awk '/CopyTo\(frame\[size/ { copy=$0; next }
     /frame\[\.\.size\]\.Clear/ { print; print copy; next }
     { print }' "$p/ToolOutput.zcs" > "$out/Candidate.zcs"
./zephyr verify "$out/Candidate.zcs" --all --il --checked --lock "$p/contracts.lock.json" --format agent
```

Expect exit 1 with `ZPH2001`. A two-byte frame and a one-byte header suffice. Clearing byte 0 first causes the copy to put zero at position 1. The counterexample gives `$index` relative to the payload, `$left` for the actual zero and `$right` for the original nonzero byte. Restore the copy before the clear. The [integration test](../../tests/Zephyr.IntegrationTests/ExampleTests.cs) checks both revisions.

## Verify and replay the repair

```sh
p=examples/AgentStream
out=artifacts/agent-stream
mkdir -p "$out"
./zephyr native "$p" --all --checked --target linux-x64 --lock "$p/contracts.lock.json" \
  -o "$out/stream.o" --bindings "$out/Stream.g.cs" \
  --evidence "$out/stream.proof.json" --certificate "$out/stream.cert.json"
./zephyr replay "$p" --all --checked --target linux-x64 --lock "$p/contracts.lock.json" \
  --binary "$out/stream.o" --bindings "$out/Stream.g.cs" \
  --evidence "$out/stream.proof.json" --certificate "$out/stream.cert.json"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
  "$out/stream.proof.json" "$out/stream.cert.json" --binary "$out/stream.o" \
  --bindings "$out/Stream.g.cs" --lock "$p/contracts.lock.json"
```

The compiler checks the C# and CIL, then [checks the final machine instructions](../../docs/native.md#overlapping-span-operations). Replay regenerates the obligations from the reviewed input. The separate checker validates the archived formulas and supplied file digests. Keep a trusted digest of the reviewed evidence if the producer is untrusted. For this example the compiler can switch to [compact certificates](../../docs/certificates.md#compact-certificates) when the decimal proof lines exceed 32 MiB. The same commands check both formats.

Run `dotnet run --project examples/NativeClient -c Release --no-build` on Arm64 macOS or Arm64/x64 Linux to exercise the generated wrappers. The [C client](../Native/check.c) compares every byte with `memmove` and `memset` for small windows, including both directions of overlap, empty spans, short destinations and buffers next to inaccessible pages.
