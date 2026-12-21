# Independently check a Zephyr proof

Use a certificate when a build machine and a reviewer have different roles. The build machine extracts verification conditions from the selected C#, CIL and optional native code. A reviewer can check the resulting logic with a [small .NET tool](../src/Tools/Zephyr.ProofChecker) whose only project dependency is [Zephyr.ProofChecking](../src/Compilers/Proofs/Zephyr.ProofChecking). It has no reference to the compiler, Z3 or the proof search engine.

**Start with a trusted extraction.** A proof can establish every formula in a fabricated archive. It cannot show that the producer extracted the right formulas or included every required method. Run fresh verification on infrastructure you control with a reviewed lock, source list, references and toolchain. Keep the SHA-256 of that evidence in a trusted channel. An agent that can change both the archive and the expected digest can substitute another problem.

## Try it with a managed patch

After `./build.sh`, from the repository root, run the following commands.

```sh
p=examples/AgentWorkflow
out=artifacts/review
mkdir -p "$out"
./zephyr build "$p/Repair.zcs" --all --lock "$p/contracts.lock.json" \
  -o "$out/Budget.dll" --evidence "$out/Budget.proof.json" \
  --certificate "$out/Budget.rup.json"

dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
  "$out/Budget.proof.json" "$out/Budget.rup.json" --binary "$out/Budget.dll" \
  --lock "$p/contracts.lock.json" --json

./zephyr replay "$p/Repair.zcs" --all --il --lock "$p/contracts.lock.json" \
  --binary "$out/Budget.dll" --evidence "$out/Budget.proof.json" \
  --certificate "$out/Budget.rup.json"
```

The standalone JSON response includes `success`, `evidenceSha256`, the recorded file digests, `obligations`, `domains` and `derivedClauses`. It also reports `certificateSchema`, `quantifiedDomains` and the number of `additionalInstances` requested by proof hints. To check the same archive on a separate machine, install the [local tool](build.md#local-nuget-packages), transfer the files and supply the digest from the trusted job as `--expect "$EVIDENCE_SHA256"`. The checker reads only the paths given on the command line. It never executes the submitted program or follows paths embedded in the evidence.

For a runnable example that includes a native object, generated interop and a mutable buffer, see [AgentCertificates](../examples/AgentCertificates).

## Check a two-revision review

A deployment agent needs the policy change a reviewer accepted. A comparison checks the candidate against the behavior of the reviewed program. A refinement checks which promises the new contract preserves for existing callers. Use the protected revision first and the proposed edit second.

```sh
p=examples/AgentWorkflow
out=artifacts/reviews
./zephyr compare "$p/Baseline.zcs" "$p/Repair.zcs" --all --lock "$p/contracts.lock.json" \
  -o "$out/Budget.dll" --evidence "$out/review.json" --certificate "$out/review.rup.json"
./zephyr replay --compare "$p/Baseline.zcs" "$p/Repair.zcs" --all --lock "$p/contracts.lock.json" \
  --binary "$out/Budget.dll" --evidence "$out/review.json" --certificate "$out/review.rup.json"
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
  "$out/review.json" "$out/review.rup.json" --lock "$p/contracts.lock.json" --binary "$out/Budget.dll" --json
```

The last command reports `reviewKind` of `compare`. Try changing a comment in a scratch copy of either input after issuing evidence. Replay rejects the changed source even when every query is unchanged. For a [compatible contract change](../examples/AgentUpgrade#hand-off-a-checked-replacement), run `refine` and `replay --refine`. The lock pins the earlier contract. A maintainer still reviews and accepts any update to that lock.

The `zephyr.evidence/v3` archive names the candidate at the top level. The `review` object records the operation, source hashes, lowered and generated trees and references for the original program. The [review reader](../src/Compilers/Proofs/Zephyr.ProofChecking/EvidenceQueries.Reviews.cs) checks the presence of both input domains, the requested relation and the dependencies for each revision. An original private lemma has the prefix `$reference.`. This keeps two proofs distinct even when an agent keeps the name and replaces the body.

As with any archive, a trusted digest or fresh extraction establishes what was reviewed. The standalone checker never opens either source tree. The evidence version and the proof encoding version are independent.

## What each check establishes

| Operation | What happens |
| --- | --- |
| `verify`, `build`, `native`, `watch`, `compare` or `refine` with `--evidence E --certificate C` | Run the ordinary verifier, construct a proof for every successful query, serialize the certificate and validate those bytes before publishing the requested artifacts. A managed output or supplied binary enables CIL checking. |
| `zephyr-check E C` | Check the exact archive digest, per-method domain coverage, query outcomes and each proof. Require `--binary`, `--bindings` and `--lock` for every corresponding digest in the archive. Reject unexpected file arguments. |
| `replay` with `--evidence E --certificate C` | Check the certificate and perform ordinary [replay](build.md#evidence-and-replay), including fresh extraction, input and toolchain comparisons and solver checks. Use the original settings. |

A certificate is an additional acceptance condition. A missing proof, unsupported expression, timeout, failed witness or invalid derivation fails the request. A previous successful output can remain on disk. Always check the current exit status. Verification failures use exit code 1, invalid arguments or I/O failures use 2 and cancellation uses 130. See `zephyr explain ZPH3008` for the compiler diagnostic.

The evidence digest covers every byte of the archive. Binary and binding hashes cover exact bytes. The review lock digest covers the decoded text re-encoded as UTF-8, preserving whitespace and line endings. A native object digest identifies the relocatable object before linking. The binding digest identifies the generated source. Neither proves the host, marshaler or external linker correct.

## Proof format

[EvidenceQueries](../src/Compilers/Proofs/Zephyr.ProofChecking/EvidenceQueries.cs) reads `zephyr.evidence/v2` for one program or `zephyr.evidence/v3` for a review, alongside a separate JSON certificate. The certificate has `schema`, `evidenceSha256` and `proofs`. Each entry corresponds to exactly one obligation, in method order and then obligation order. The checker rejects duplicate JSON properties with the .NET [document](https://learn.microsoft.com/en-us/dotnet/api/system.text.json.jsondocumentoptions.allowduplicateproperties?view=net-10.0) and [serializer](https://learn.microsoft.com/en-us/dotnet/api/system.text.json.jsonserializeroptions.allowduplicateproperties?view=net-10.0) options. It also rejects unknown certificate properties. All certificate versions depend on the checker's deterministic circuit encoding. Regenerate proofs after changing that encoding.

* A `domain` query must be satisfiable. The [quantified case](#quantified-domains) uses a model and a proof. Otherwise `assignment` is a string of zeros and ones, one per Boolean variable in construction order, and `steps` is null. Every clause must have at least one true literal. This guards against proofs based on an impossible entry condition.
* Every other query describes a potential failure and must be unsatisfiable. `assignment` is null and `steps` contains ordered proof lines. In `zephyr.rup/v1` these are arrays of integers. Each line contains the proposed literals, a zero separator and positive clause identifiers. Positive literals mean true. Negative literals mean false. Clause IDs start at one with the original circuit clauses and extend in proof order.

The [checker](../src/Compilers/Proofs/Zephyr.ProofChecking/ResolutionChecker.cs) negates each proposed clause and visits the indicated antecedents in order. Each intermediate antecedent must force exactly one new literal. The last must contradict the accumulated assignments. Only then may later steps cite the new clause. The last derived clause must be empty. For instance, if clauses 2 and 3 are `x` and `¬x`, the step `[0,2,3]` finishes the proof.

This is a restricted form of [reverse unit propagation](https://www.cs.utexas.edu/~marijn/drup/) with ordered hints inspired by [LRAT](https://arxiv.org/abs/1612.02353). The JSON format is specific to Zephyr. It permits no additional axioms from the producer, deletion commands or fresh variables. The [producer](../src/Compilers/CommandLine/Zephyr.CommandLine/Certificates) uses conflict-driven search, probes for equivalent gates, restarts and trims unused derivations. Those heuristics have no authority to accept a result.

### Rechecking older certificates

Clause and variable numbers depend on circuit construction. An older checker always copied the extracted bits of a widened word. The current checker [recovers the original word](self-verification.md#bit-vector-layout) when the extraction selects it exactly. That can cancel a later arithmetic operation, so later gates can have different numbers even though the formulas agree.

The three certificate formats predate this optimization. If a fully reconstructed query reused a low word and its assignment or refutation fails, the checker restarts from the first query once with the original numbering. The entire certificate must pass with one layout. Both layouts use the same checks and limits for assignments, hints, quantified models and requested instances. There is no retry for malformed input during parsing or a digest mismatch. [Compatibility tests](../tests/Zephyr.IntegrationTests/CertificateLayoutTests.cs) include mixed layouts and deliberate corruption.

### Compact certificates

The compiler uses `zephyr.rup/v3` if a proof needs a quantified model or additional predicate instances. For the remaining certificates it writes `zephyr.rup/v1` whenever it fits in 32 MiB. Otherwise it tries `zephyr.rup/v2` under the same size limit. Use a checker with v2 support for these larger proofs. The [stream example](../examples/AgentStream/README.md#verify-and-replay-the-repair) exercises this path. The archive, domain witnesses, order of literals and hints, and resolution rules all stay the same.

In v2 and v3, each refutation's `steps` is a base64 string. Decode it to bytes, then read complete lines until the bytes run out.

1. Read the number of integers in the line as an unsigned 32-bit integer. Count the zero separator and all hints. The minimum is two.
2. Start `previous` at zero for **each** line. Read that many unsigned integers. Each one represents the signed difference from the previous word, wrapping at 32 bits. Even codes `2k` mean `k` and odd codes `2k + 1` mean `-k - 1`. Add the difference to `previous` with 32-bit wraparound and use this signed result as both the next word and the new `previous`.
3. For both the count and the differences, read seven bits per byte, least significant group first. Bit 7 indicates another byte follows. Reject an incomplete integer, a redundant final zero group or a fifth byte greater than 15.

For example, `[0,2,3]` becomes `03 00 04 02` in hex, or `AwAEAg==` in base64. The [decoder](../src/Compilers/Proofs/Zephyr.ProofChecking/Certificate.Packed.cs) checks the remaining bytes and the archive-wide budgets of 16,777,216 integers and 1,048,576 lines before allocating each line. Zephyr [verifies the integer operations](self-verification.md#proof-integers) in the checker itself.

### Quantified domains

[AgentPlan](../examples/AgentPlan) calls a private helper under the precondition `forall(d in decisions => d == 1 || d == 2)`. The helper must have at least one legal input. Checking a few positions could miss the one byte that invalidates a candidate. For this reason the certificate has to describe the whole input and establish the universal statement.

The [producer](../src/Compilers/CommandLine/Zephyr.CommandLine/Certificates/CertificateSearch.cs) first solves a finite set of observations. It extends those answers to total functions using a default result and explicit exceptions. The [checker](../src/Compilers/Proofs/Zephyr.ProofChecking/FormulaReader.Models.cs) parses the original formula again under that interpretation and constructs a circuit for any violation. This includes a false top-level assertion, a claimed universal with a bad index or a claimed failure whose supplied index actually passes. The producer must supply a checked refutation of that circuit. An unsuccessful proposal can reveal a new position to try.

The `zephyr.rup/v3` format uses the compact step encoding above. A query can carry a `model` or `instances`. The checker rejects their use together.

* A quantified `domain` entry has a `model`, null `assignment` and a refutation in `steps`. Each entry of `model.symbols` interprets one declaration in order. It starts with the default result bits. Each following row contains the argument bits in order and the result bits. An array contributes its index as the final argument. All words are least-significant bit first and a Boolean uses one bit. Scalars have no rows. The checker rejects duplicate argument keys, mismatched widths and nonbinary characters.
  Each string in `model.predicates` corresponds to one universal in parse order. An empty string claims that it holds everywhere. A nonempty string gives one index where it fails. For each positive claim the circuit has a fresh arbitrary index of the declared width.
* A refutation may carry `instances`. Each requests a further check of a particular universal at an index. The checker reconstructs the predicate from its original lexical environment and asserts that **if it is true**, it holds at that position. A hint can give a concrete `index` or the zero-based ordinal `term` of a free bit-vector expression. For a packed pair, `term` selects the high half and `low` the low half. Positions refer to the first 8,192 bit-vector expressions completed outside binders, in parser order. Hints cannot introduce a new assumption about the contents of a buffer.

The checker allows at most 1,024 exceptional rows per symbol, 1,048,576 symbol bits per model and 512 extra instances per query, subject to the parsing and expansion limits below. Nested universals and models outside these limits can prevent certification. The search can also fail to find a suitable default and exceptions within its budget. The command then fails with `ZPH3008`.

## Formula boundary

The compiler build checks the [gate reductions, cache keys and truth tables of the clause writers](self-verification.md#boolean-gates) against the actual checker DLL. Each new AND, XOR or selection gate must preserve exactly the satisfying assignments for that operator. This covers one part of the translation from a formula to clauses.

The [reader](../src/Compilers/Proofs/Zephyr.ProofChecking/FormulaReader.cs) accepts a bounded fragment of the SMT-LIB printed by Zephyr. It expects declarations followed by one assertion. Unknown commands, names, sorts and operations are errors. Program variables have a separate prefix so that the printer's local `let` bindings cannot capture a parameter named `a`.

* [Boolean logic](https://smt-lib.org/theories-Core.shtml), simultaneous lexical `let` bindings and [fixed-size bit vectors](https://smt-lib.org/theories-FixedSizeBitVectors.shtml) of width 1–128 reduce to an explicit Boolean circuit. The [operators](../src/Compilers/Proofs/Zephyr.ProofChecking/FormulaReader.Operations.cs) include signed and unsigned comparisons, modular arithmetic, multiplication, division, remainder, shifts, extension, extraction and concatenation. C# exception and overflow conditions are separate obligations. The reader respects SMT-LIB division by zero. It can cancel equal-width sums modulo their width. Moving a summand across a signed comparison requires interval bounds for both expressions.
* [Arrays](https://smt-lib.org/theories-ArraysEx.shtml) support scalar reads and writes, constant arrays, conditional arrays and the array lambdas Zephyr uses for memory updates. A conditional array requires the same index and element sorts on both branches. Each read selects the corresponding element from each branch at the same index. Later stores take precedence over the selected value. Observed applications of uninterpreted functions and base arrays use [Ackermann reduction](https://ktiml.mff.cuni.cz/~kucerap/satsmt/presentation/satsmt-05.pdf#page=48). Equal arguments must give equal results. The finite graph extends to a total function by assigning arbitrary results on unobserved inputs. Whole-array equality is outside this fragment.
* A refutation can contain non-nested universal predicates with one bit-vector index. For each predicate, a fresh symbolic index witnesses failure if the predicate is false. A true predicate must hold at all matching witnesses and observed free input variables. Any original model extends to this finite problem by choosing a counterexample for every false predicate. Unsatisfiability of the finite problem therefore excludes an original model. The converse may fail. A [quantified domain](#quantified-domains) therefore needs a separate proof.

The checker applies resource limits. Each file can be at most 32 MiB with at most 10,000 queries per archive. A formula has limits of 250,000 token reads, 192 active expression frames, 16 universal predicates, 160,000 variables and four million Boolean operations. Refutations have a 64 million literal-visit budget per query. Search has at most two attempts per query, each limited to 50,000 conflicts and about two million trace integers. Both share the `--timeout` budget. For a quantified query the search allows up to 32 rounds of proposing and checking models within that same time limit. More time cannot lift the structural limits. Use process-level memory and time limits when checking untrusted files.

## Trust and tests

For the archived formulas, the trusted components include the JSON reader, SMT-LIB parser, circuit translation, proof checker, digest code and .NET execution environment. Their implementation is tested and has no machine-checked soundness theorem. End-to-end claims still depend on the reviewed specification, trusted extraction, correct serialization of solver expressions and the [execution model](verification.md). A certificate removes the need to trust a solver's yes/no answer for the recorded formulas. It does not validate arbitrary C#, runtime services, scheduling or the JIT.

The [circuit tests](../tests/Zephyr.Tests/CircuitTests.cs) exhaust small widths and sample larger operands. [Quantified certificate tests](../tests/Zephyr.IntegrationTests/QuantifiedCertificateTests.cs) exhaust Boolean tables over two-bit positions, including each possible negative witness. [Semantic comparisons](../tests/Zephyr.IntegrationTests/CertificateSemanticsTests.cs) cover wrapping, widening, functions, stores, lambdas and quantified predicates. [Integration tests](../tests/Zephyr.IntegrationTests/CertificateTests.cs) compare generated proofs with exhaustive search on small formulas and tamper with the archive, witness, proof, lock, interop and artifact.
