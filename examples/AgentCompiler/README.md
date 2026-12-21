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
| Replace OR with addition on the original masked fields | `comparison.json` checks the whole selected interface. `reviewed.proof.json` and `reviewed.rup.json` cover both revisions and the comparison. | The masked displacement occupies the low 26 bits. The opcode occupies the other six. The two forms agree for every input. |

The script issues a [two-revision certificate](../../docs/certificates.md#check-a-two-revision-review) for the successful edit. It replays the comparison against both sources and the exact candidate DLL. The standalone checker then checks the recorded obligations against that DLL and the original lock. This includes the comparison of behavior the contract leaves open. A reviewer still decides whether to merge the change.

## Change the code that checks proofs

The same script reviews two edits to [GateEncoding.zcs](../../src/Compilers/Proofs/Zephyr.ProofChecking/Verified/GateEncoding.zcs). This code writes clauses for Boolean gates in the certificate checker. Losing even one valid assignment could let a false claim pass.

* `consensus.json` contains `ZPH2001`. The edit negates the last literal of the clause `!B || !C || output` for `A ? B : C`. When both alternatives are true, the output must be true for either value of A. The new clause forbids that output. The [truth table](../../docs/self-verification.md#boolean-gates) catches the error even though the clause is well formed.
* `truth-table.json` contains `ZPH3001`. The edit flips the mask for A throughout the model. The equations still hold under the relabeling. The text of each `ensures` clause is identical, but the lock also covers the values of referenced constants.

Two more edits to [GateReduction.zcs](../../src/Compilers/Proofs/Zephyr.ProofChecking/Verified/GateReduction.zcs) change what happens before any clauses are written. Both fail with `ZPH2001`.

* In `gate-choice.json`, inspect `yes` and `no`. They name the same variable with opposite signs. For `condition ? !no : no` the correct reduction is `condition ^ no`. Using `yes` as the second operand flips the result for either truth value of the selector.
* In `gate-key.json`, look for a negative `condition` and two different alternatives. A cache that stores only positive selectors must treat `!c ? yes : no` as `c ? no : yes`. Removing the swap makes two different choices share a cache entry.

The `packed-overflow.json` review changes the largest allowed fifth byte in [ProofEncoding.Read](../../src/Compilers/Proofs/Zephyr.ProofChecking/Verified/ProofEncoding.zcs) from 15 to 16. Four groups have already consumed 28 bits, so only four bits remain. With `80 80 80 80 10` in hex, the extra bit would disappear when shifted into a 32-bit word. The contract requires a rejection. `ZPH2001` identifies the input and the incorrectly accepted length. See the [wire format](../../docs/certificates.md#compact-certificates).

The `model-bit.json` review reverses the two Boolean values in [ModelRules.Decode](../../src/Compilers/Proofs/Zephyr.ProofChecking/Verified/ModelRules.zcs). The checker pins literal 1 to true. Reading the character `0` must therefore yield literal `-1`. `ZPH2009` reports the first disagreement between a character and the decoded prefix. [AgentPlan](../AgentPlan) uses this decoder when checking an approval over the whole batch.

The `sign-bit.json` review changes [WordBits.Extend](../../src/Compilers/Proofs/Zephyr.ProofChecking/Verified.Words/WordBits.zcs) to repeat the first literal. Look at `signed` and the two ends of `input`. For the two-bit number `10` the reader stores the low bit first. Sign extension to three bits must produce `110`. Repeating the first bit would give `010` and change a negative operand into a positive one. `ZPH2001` rejects that edit.

Three other edits exercise the same checker.

* `digest.json` extends the hexadecimal alphabet through `g`. The prefix invariant in [EvidenceFormat](../../src/Compilers/Proofs/Zephyr.ProofChecking/Verified/EvidenceFormat.zcs) catches the first invalid character.
* `divisor.json` sets the count to 1 on every true bit. The loop invariant rejects the second true bit with `ZPH2009`. Without that check, the edit would treat a word with several set bits as a power of two. The two-bit divisor `11` represents 3. Replacing division by 3 with a shift by one would give an incorrect quotient for 2.
* `distance.json` advances a shift stage by one instead of doubling its distance. The first two stages agree. The third must select a shift by four.

To check both groups without applying edits, run the following commands. Their [separate proof archives](../../docs/self-verification.md#bootstrap-and-trust) refer to the same product DLL.

```sh
p=src/Compilers/Proofs/Zephyr.ProofChecking
for group in Verified Verified.Words; do
  ./zephyr verify "$p/$group" --all --il --lock "$p/$group/contracts.lock.json"
done
```

## Check the compiler's interpretation of a lookup table

In `byte-order.json` an edit to [OperandReader.ReadElement](../../src/Compilers/Verification/Zephyr.Verification/Verified/OperandReader.zcs) interprets two bytes of embedded data in big-endian order. The postcondition spells out the shifts independently. Look at `bytes[0]`, `bytes[1]` and `$result` in the counterexample. For example, the bytes `[1, 0]` represent the value 1 in the assembly. The changed reader reports 256. An agent changing the decoder can fix just that case without changing any contracts.

Next, `table-shift.json` changes the spacing between bytes in [TableEncoding.Pack](../../src/Compilers/Verification/Zephyr.Verification/Verified/TableEncoding.zcs) from eight bits to seven. `ZPH2009` points at the loop invariant that must recover **every** byte already packed. Two neighboring bytes can now overlap. Keep the eight-bit spacing, including for tables whose current values happen to be small.

In `table-overread.json` the agent tries to compare seven bytes with one eight-byte load. The `NextBlock` contract requires the next offset to stay inside the table or at its end. `ZPH2001` gives a starting offset with exactly seven bytes left and a maximum width of eight. A fast comparison can still use four, two and one byte without touching the next page. [AgentCommands](../AgentCommands) uses this code to check tool names.

In `field-shift.json` the edit changes the shift mask from 63 to 31 in [BufferLayout.Field](../../src/Compilers/Verification/Zephyr.Verification/Verified/BufferLayout.zcs). Multiply the reported index by the element width and take the remainder modulo 64. The result is in the upper half of the word. The edit places that field 32 bits too low and could overwrite its neighbor. The locked position formula rejects the change with `ZPH2001`.

## Review a change to control flow

An agent wants to accept a jump to a lower byte offset in a switch. Roslyn can emit such a jump for a shared case body. The compiler proposes an order for the instructions and checks that each edge moves forward **in that order**. The [production rule](../../src/Compilers/Verification/Zephyr.Verification/Verified/ControlFlow.zcs) checks the ordinary successor, conditional branches and switch targets.

The script replaces `rank[target] <= current` with `rank[target] < current` in the rejection test. Open `branch-order.json`. The first failure, `ZPH2009`, points to the loop invariant. The counterexample has a target with the same rank as its source. In particular, the changed code would be willing to accept a jump back to the very same instruction. An agent might relax the invariant as well. In `branch-invariant.json`, `ZPH2001` shows that this second edit fails the method's postcondition. Keep the strict increase requirement. A real loop needs a source invariant and a separate check of each iteration.

See [self-verification](../../docs/self-verification.md) for the checks on the actual compiler assemblies.
