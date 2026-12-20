# Keep a tool name exact

A worker receives exactly one line per tool request. The only names it understands are `read` and `apply_patch`. The first picks the read handler. The second queues a proposal for review. The host still has to authenticate the request, enforce its own permissions and make sure the reviewed revision is current. A route alone never authorizes an operation.

[Protocol.zcs](Policy/Protocol.zcs) checks three decisions.

| Call | Promise | Examples |
| --- | --- | --- |
| `Classify(name)` | Compare every byte, including length. Return `Read` for `read`, `Review` for `apply_patch` and `Reject` for everything else. | `read.more`, `READ`, a trailing zero and a visually similar Unicode name all fail. |
| `ParseChecked(line)` | Check for `call ` at the start and CRLF at the end. Route the bytes between them. | `call read\r\n` selects `Read`. `call read\n` throws `ArgumentException`. `call read\r\ncall apply_patch\r\n` is one unknown name and returns `Reject`. |
| `SameProposal(reviewed, pending)` | Accept exactly equal, nonempty byte sequences. | Changing one byte or appending an extra operation invalidates the comparison. Two empty proposals fail. |

Run from the repository root after `./build.sh`. The [host](Program.cs) checks all 8,192 ways to insert, delete or replace one byte in the two names, counting edits by position. It also tests malformed lines and simulates a proposal changing after review.

```sh
dotnet run --project examples/AgentCommands -c Release --no-build
```

## Review an agent's patch

A coding agent proposes using `StartsWith` for a fast check of the first four bytes. The [review script](review.sh) writes each proposal, report and proof to a new directory under `artifacts/`. It leaves the policy and its [reviewed lock](contracts.lock.json) unchanged.

```sh
./examples/AgentCommands/review.sh
```

| Report | What the agent changed | What to look for |
| --- | --- | --- |
| `Prefix.json` | Only the implementation of `Classify` | `ZPH2001` with `name.Length` greater than four and the bytes `114 101 97 100`. The witness begins with `read`. |
| `Caller.json` | Also let the classifier's promise accept a prefix | `ZPH2001` in `Parse`. The caller still promises exact names. |
| `Weakened.json` | Changed both methods' promises | The revised program verifies by itself. `ZPH3001` rejects the new contract hashes against the reviewed lock. |
| `comparison.json` | Restored both promises and added `name.Length == 4` before the prefix test | `compare` checks the candidate's compiled behavior against the original source across the full input domain. |

The repaired check is equivalent to `SequenceEqual("read"u8)`. The example keeps the direct spelling in production. A successful proof of equivalence makes no claim about which version is faster.

## Inspect the proof

The script also builds a Linux x64 object for the repair. It reruns the verifier from the reviewed inputs and independently checks the recorded formulas, object, generated C# bindings and lock. To repeat this for the original policy on Arm64, run the following from the repository root.

```sh
p=examples/AgentCommands
out=artifacts/command-proof
mkdir -p "$out"
./zephyr native "$p/Policy" --all --checked --target linux-arm64 --lock "$p/contracts.lock.json" \
  -o "$out/commands.o" --bindings "$out/Protocol.g.cs" \
  --evidence "$out/commands.json" --certificate "$out/commands.cert.json"
./zephyr replay "$p/Policy" --all --checked --target linux-arm64 --lock "$p/contracts.lock.json" \
  --binary "$out/commands.o" --bindings "$out/Protocol.g.cs" \
  --evidence "$out/commands.json" --certificate "$out/commands.cert.json"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
  "$out/commands.json" "$out/commands.cert.json" --binary "$out/commands.o" \
  --bindings "$out/Protocol.g.cs" --lock "$p/contracts.lock.json"
```

[Managed guards](../../docs/verification.md#checked-managed-entry-points) and [native bindings](../../docs/native.md) check the envelope before entering the kernel. A direct C caller must establish those conditions itself. The [C tests](../Native/check.c) put names and proposals next to inaccessible pages to catch overreads. The host owns the byte arrays and must keep them stable throughout a call. `SameProposal` can stop at a mismatch. Use it for public request data only.

See [span comparisons](../../docs/language.md#span-comparisons) for the supported operations, [AgentDispatch](../AgentDispatch) for a separate permissions policy and [AgentLeases](../AgentLeases) for rejecting stale worker completions.
