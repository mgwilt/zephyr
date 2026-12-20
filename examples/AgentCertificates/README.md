# Review a patch gate without installing a solver

An agent has approval to edit a particular workspace revision. It sends a bit mask describing the kinds of changes it wants to make. The caller holds the workspace lease, supplies the revision and classifies the changes. The first byte of a review record is zero until the approval has been claimed. Later bytes belong to the reviewer.

[PatchGate.zcs](Policy/PatchGate.zcs) accepts exactly the first nonempty request whose bits are all allowed and whose revision matches. The [review lock](contracts.lock.json) pins the acceptance rule, the successful state transition and the frame condition for the remaining bytes. The implementation finds forbidden bits with `requestedChanges & ~allowedChanges`. The contract specifies the equivalent subset test using intersection.

## Run the workflow

From the repository root run `./build.sh`. The [project](AgentCertificates.csproj) uses native SDK mode and requests a certificate. The build also runs the independent checker on the object and bindings. On macOS Arm64 or Linux Arm64 and x64 it links the object and runs all 65,536 permission pairs under matching, stale and repeated requests. Other platforms cross-compile for Linux Arm64.

On a supported host, try two requests against the same approval. The arguments are the approved revision, current revision, allowed mask and a sequence of request masks in decimal.

```sh
dotnet run --project examples/AgentCertificates -c Release --no-build -- 7 7 3 1 2
```

```json
{"requested":1,"accepted":true,"claimed":true,"reviewer":42}
{"requested":2,"accepted":false,"claimed":true,"reviewer":42}
```

The second request is denied, so the process exits with code 1. Try `7 7 3 4 2` to see a denied request leave the approval available for a later allowed one. Each invocation starts a new record. The [host](Program.cs) does no file editing and persists no state. The proof assumes valid storage and sequential exclusive access. It cannot authenticate a revision, classify the actual patch or prevent concurrent claims by other processes.

## Independent review

The following commands inspect the SDK outputs without loading the object or invoking Roslyn, the linker or a solver. Run them from the repository root.

```sh
prefix=artifacts/obj/AgentCertificates/release/zephyr-native/AgentCertificates.native
report=artifacts/reports/claim-Release
checker=artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll
lock=examples/AgentCertificates/contracts.lock.json
dotnet "$checker" "$report.proof.json" "$report.rup.json" \
  --binary "$prefix.o" --bindings "$prefix.g.cs" --lock "$lock" --json
```

A trusted build can send the `evidenceSha256` value to reviewers through a separate channel. Check that value with `--expect` when reviewing transferred files. An agent's own digest cannot authenticate its extraction. See the [certificate model](../../docs/certificates.md) for the exact boundary.

To see what happens if a generated file changes, copy the bindings and append a blank line. This check should exit with code 1 even though recompiling the edit might produce identical behavior.

```sh
cp "$prefix.g.cs" artifacts/altered.g.cs
printf '\n' >> artifacts/altered.g.cs
dotnet "$checker" "$report.proof.json" "$report.rup.json" \
  --binary "$prefix.o" --bindings artifacts/altered.g.cs --lock "$lock" --json
```

## Task for a coding agent

Ask an agent to combine the two early returns, keep the lock unchanged and preserve every unclaimed record on denial. Give it only a working copy of the policy. Have a trusted job select the inputs, supply the reviewed lock and run these checks. The commands also work on the original source.

```sh
p=examples/AgentCertificates
out=artifacts/patch-gate
mkdir -p "$out"
./zephyr native "$p/Policy" --all --target linux-x64 --lock "$p/contracts.lock.json" \
  -o "$out/claim.o" --bindings "$out/claim.g.cs" --evidence "$out/claim.proof.json" \
  --certificate "$out/claim.rup.json" --report "$out/report.json"
./zephyr replay "$p/Policy" --all --target linux-x64 --lock "$p/contracts.lock.json" \
  --binary "$out/claim.o" --bindings "$out/claim.g.cs" --evidence "$out/claim.proof.json" \
  --certificate "$out/claim.rup.json"
```

For a negative exercise, remove the revision guard in a working copy. The verifier can produce a stale request that gets accepted. Weakening the postcondition in that copy will also fail the lock check. Protect the job and the lock from changes made by the candidate.
