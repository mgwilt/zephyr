# Verify a patch before it leaves the review queue

An agent sends a patch over a binary channel. The host has an immutable copy of the reviewed bytes, the nonzero request ID and the reviewed base revision. A stale agent can send an earlier payload under the current ID. A serializer edit can silently swap the byte order of the revision. [Patch.Matches](Policy/Patch.zcs) accepts a frame only if **every field and every payload byte** matches the approval.

| Bytes | Meaning |
| --- | --- |
| 0 | Protocol version 1 |
| 1–2 | Payload length, unsigned big-endian, 1 through 65,535 |
| 3–6 | Base revision, unsigned little-endian |
| 7–14 | Request ID, unsigned big-endian |
| 15 | Apply-patch opcode 2 |
| 16 onward | The complete reviewed patch, with no trailing bytes |

`TrySeal` writes a header into a frame that already contains the payload. The `modifies` clause limits its authority to the first 16 bytes. On failure it preserves every byte. `Matches` checks the header and uses a loop invariant to prove that the first `i` bytes match. That proof includes the final byte even at the maximum payload size.

A successful acknowledgment takes nine bytes. `TryAcknowledge` writes the ID before it sets the status byte. If the buffer is too short, it leaves it untouched. `Acknowledged` returns zero on a short or unsuccessful response and ignores storage after byte nine.

## Exercise a serializer regression

From the repository root, run the [host](Program.cs) and verify the four methods under the same checked arithmetic setting as the project.

```sh
p=examples/AgentEnvelope
out=artifacts/envelope
mkdir -p "$out"
dotnet run --project "$p" -c Release
./zephyr verify "$p/Policy" --all --checked --il --lock "$p/contracts.lock.json"
```

Suppose an agent tries to standardize every field on network byte order. This edit changes the writer and preserves the original contract. The final command should exit with status 1.

```sh
sed 's/WriteUInt32LittleEndian(frame/WriteUInt32BigEndian(frame/' \
  "$p/Policy/Patch.zcs" > "$out/Swapped.zcs"
./zephyr verify "$out/Swapped.zcs" --all --checked --lock "$p/contracts.lock.json" --format agent
```

Find `ZPH2001` and `counterexample.revision`. For revision 1, a big-endian writer stores `00 00 00 01`. An existing reader interprets this as 16,777,216. Restore the little-endian write. Changing the reader and the postcondition as well changes the contract and trips the lock. An intentional protocol migration needs a separate review.

## Check the native output

```sh
./zephyr native "$p/Policy" --all --checked --lock "$p/contracts.lock.json" \
  --target linux-x64 -o "$out/patch.o" --bindings "$out/Patch.g.cs" \
  --evidence "$out/patch.json" --certificate "$out/patch.cert.json"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
  "$out/patch.json" "$out/patch.cert.json" --binary "$out/patch.o" \
  --bindings "$out/Patch.g.cs" --lock "$p/contracts.lock.json"
```

The [C client](../Native/check.c) checks a separate byte-by-byte implementation with misaligned pointers, surrounding canaries and inaccessible pages. [NativeClient](../NativeClient/Program.cs) calls the generated .NET bindings.

The verifier assumes stable storage throughout a call. The host must authenticate the approval, keep the reviewed copy independent of the candidate, compare against the current revision, apply those same bytes and consume the approval atomically. The format itself provides no authentication or replay protection. The example host performs no file writes or patch application.
