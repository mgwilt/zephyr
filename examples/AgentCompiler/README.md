# Review patches to Zephyr's compiler and proof checker

## Change a branch instruction

An agent wants to replace bitwise OR with addition when assembling an unconditional jump. Keep the [reviewed contract](../../src/Compilers/Native/Zephyr.Native/Verified/contracts.lock.json) and the [independent decoder](../../src/Compilers/Verification/Zephyr.Verification/Verified/DecoderRules.zcs) fixed. The jump must encode exactly the requested signed displacement and preserve all opcode bits. A zero or out-of-range request must be rejected.

Run the [review](review.sh) from the repository root. It works on copies of the production source in a new directory under `artifacts/`. The built DLLs in that directory are isolated review samples. The script leaves the actual encoder and its lock untouched.

```sh
./examples/AgentCompiler/review.sh
```

| Proposal | Evidence to inspect | Review decision |
| --- | --- | --- |
| Change the high bits from `0x14000000` to `0x1C000000` | `opcode.json` contains `ZPH2001` and a nonzero displacement | Reject. A valid request can produce the wrong instruction. |
| Change the expected opcode from 5 to 7 too | The candidate builds in isolation. `contract.json` contains `ZPH3001` | Reject. The promise changed with the implementation. |
| Submit the original source alongside that altered DLL | `binary.json` reports a failed postcondition in the CIL layer | Reject. The source on its own would pass. |
| Replace OR with addition on the original masked fields | `comparison.json` checks the whole selected interface. `reviewed.proof.json` and `reviewed.rup.json` cover the candidate build. | The masked displacement occupies the low 26 bits. The opcode occupies the other six. The two forms agree for every input. |

The standalone checker checks the certificate against the candidate DLL and the original lock. The equivalence check and the certificate answer separate questions. The certificate covers the candidate's obligations. The comparison also guards behaviors that a contract may leave open. A reviewer must still decide whether a change is worth merging.

## Change the code that checks proofs

The same script reviews two edits to [GateEncoding.zcs](../../src/Compilers/Proofs/Zephyr.ProofChecking/Verified/GateEncoding.zcs). This code writes clauses for Boolean gates in the certificate checker. Losing even one valid assignment could let a false claim pass.

* `consensus.json` contains `ZPH2001`. The edit negates the last literal of the clause `!B || !C || output` for `A ? B : C`. When both alternatives are true, the output must be true for either value of A. The new clause forbids that output. The [truth table](../../docs/self-verification.md#boolean-gates) catches the error even though the clause is well formed.
* `truth-table.json` contains `ZPH3001`. The edit flips the mask for A throughout the model. The equations still hold under the relabeling. The text of each `ensures` clause is identical, but the lock also covers the values of referenced constants.

To reproduce the source checks without the simulated edits, run `./zephyr verify src/Compilers/Proofs/Zephyr.ProofChecking/Verified --all --il --lock src/Compilers/Proofs/Zephyr.ProofChecking/Verified/contracts.lock.json`.

See [self-verification](../../docs/self-verification.md) for the checks on the actual compiler assemblies.
