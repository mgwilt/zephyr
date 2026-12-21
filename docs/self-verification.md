# How Zephyr checks its own compiler

The compiler uses Zephyr for selected production methods. Every ordinary build of the command-line compiler checks the contracts in six source groups across the five components below and validates the CIL in the DLLs it just built. The repository build adds a certificate for each set of obligations. The same code handles real editor requests, object generation, verification and certificate checking.

| Component | What the specification requires |
| --- | --- |
| [C# front end](../src/Compilers/CSharp/Zephyr.CSharp/Verified/SourceMap.cs) | Binary search terminates inside the map. The preceding offset is strictly smaller and the selected offset reaches the query or the end sentinel. These conditions characterize the first match on a monotone source map. |
| [Native emitter](../src/Compilers/Native/Zephyr.Native/Verified) | An Arm64 branch preserves its exact displacement and condition. An x64 patch changes only four bytes and decodes to the intended target. The [instruction writer](../src/Compilers/Native/Zephyr.Native/Verified/InstructionWriter.zcs) emits every Arm64 word as four little-endian bytes with a loop proof. Register rewrites preserve unrelated bits. Stack slots round-trip, and live-register masks account for reads and kills. |
| [Translation validator](../src/Compilers/Verification/Zephyr.Verification/Verified/DecoderRules.zcs) | The [operand readers](../src/Compilers/Verification/Zephyr.Verification/Verified/OperandReader.zcs) accept only complete 32- and 64-bit fields, return the exact bits and advance by the field width. The same module decodes embedded 1-, 2-, 4- and 8-byte array and stack initializer elements. Its specification fixes every byte position, including the high bit of an unsigned 64-bit value. The separate [table encoder](../src/Compilers/Verification/Zephyr.Verification/Verified/TableEncoding.zcs) packs up to eight bytes into a native immediate. An indexed invariant recovers every input byte by shifting and masking. Every unused high bit must be zero. For span comparisons, `NextBlock` chooses the largest supported width that fits and returns the next offset strictly inside or at the end of the table. CIL switch tables and relative branches stay inside the method or return a rejection sentinel. Arm64 displacements have the correct signed range and payload. An x64 store cannot target the return address or incoming arguments. The [register analysis](../src/Compilers/Verification/Zephyr.Verification/Verified/RegisterAnalysis.zcs) maps each decoded stack displacement to its exact slot and tracks which registers a copy loop reads before overwriting. Natural field alignment adds less than one unit of padding. |
| [Proof search](../src/Compilers/CommandLine/Zephyr.CommandLine/Verified/WatchRules.zcs) | Watch lists separate polarities. A replacement watch skips only false literals and stops at the first candidate. Exhausting the tail proves that every candidate was false. |
| [Certificate checker](../src/Compilers/Proofs/Zephyr.ProofChecking/Verified/ClauseRules.zcs) | [Gate simplifications and clause writers](#boolean-gates) preserve the exact truth table of AND, XOR and conditional selection. A Boolean domain witness must satisfy each clause. The [model decoder](#model-bits) accepts exactly binary digits and preserves each value and its position. [Bit-vector operations](#bit-vector-layout) preserve bit order and sign extension. A trail update preserves every other slot. An accepted conflict has no non-false literal. An accepted unit has exactly one unassigned position. Rejection identifies a satisfied or malformed literal or two unassigned positions. Only the final hint may supply the contradiction. The [integer decoder](#proof-integers) accepts exactly the shortest complete encodings. |

The emitter and decoder use different code. The contracts express the byte order using shifts and masks, so a matching mistake in the modeled read and write operations alone cannot satisfy them. The writer receives a freshly allocated array of the checked size. Both readers accept any signed position and return `(0, -1)` on a truncated field or invalid offset. Tests also check [round trips between them](../tests/Zephyr.Tests/CompilerKernelTests.cs) and [truth tables for small clauses](../tests/Zephyr.Tests/ClauseRulesTests.cs).

## Packed local buffers

The [native emitter](../src/Compilers/Verification/Zephyr.Verification/Arm64/Arm64Lowerer.Buffers.cs) calls three verified [layout functions](../src/Compilers/Verification/Zephyr.Verification/Verified/BufferLayout.zcs). `WordCount` reserves the fewest 64-bit words covering the byte count. `ShiftScale` maps the element width to the shift used for runtime indexing. `Field` locates the word, shift and mask for a constant index. The contract ties the absolute bit position to the index and width and excludes bits outside the field, including at width 64.

The [layout tests](../tests/Zephyr.Tests/BufferLayoutTests.cs) cover every legal field and byte count. The [agent review](../examples/AgentCompiler) discards the high bit of a shift and shows an upper field landing in the lower half. The machine checker calculates field locations independently and compares the decoded instructions with the source.

## Control flow

A switch can share a case body placed earlier in the method. For a loop-free method with such a backward jump, the [CIL decoder](../src/Compilers/Verification/Zephyr.Verification/Cil/CilInstruction.cs) proposes a topological order. Each instruction receives a positive rank. The decoder calls [ControlFlow.Advances](../src/Compilers/Verification/Zephyr.Verification/Verified/ControlFlow.zcs) with the original offset, the fallthrough offset or `-1` for no fallthrough, and every explicit destination. The contract accepts exactly the valid sources for which **every** successor has a higher rank. Following a directed cycle would have to increase the rank and return to the original rank.

The proof covers the edge check, including the loop over switch targets. Decoding the instruction boundaries, identifying fallthrough and supplying every edge remain responsibilities of the caller. The [ordering tests](../tests/Zephyr.Tests/CilOrderingTests.cs) compare the implementation with transitive closure on all 65,536 four-vertex directed graphs. [AgentCompiler](../examples/AgentCompiler/README.md#review-a-change-to-control-flow) demonstrates an invalid change to the ordering rule.

## Model bits

[ModelRules.Decode](../src/Compilers/Proofs/Zephyr.ProofChecking/Verified/ModelRules.zcs) translates concrete inputs in [quantified certificates](certificates.md#quantified-domains). The first circuit clause fixes literal 1 to true. At each position the character `1` must therefore become `1` and `0` must become `-1`. The method returns false on any other character. Its two prefix invariants cover the input alphabet and the input-output correspondence. An invalid input can leave a partial output, which the caller discards.

The [tests](../tests/Zephyr.Tests/DomainModelTests.cs) exercise every UTF-16 code unit. [AgentCompiler](../examples/AgentCompiler) deliberately swaps the two values. Parsing the model layout, reconstructing the formula and deciding which quantified positions to check remain separate parts of the checker.

## Bit-vector layout

The [formula reader](../src/Compilers/Proofs/Zephyr.ProofChecking/FormulaReader.cs) stores the least significant bit first. Each slot contains a Boolean literal, which may represent an unknown bit. For a width of up to 128 bits, [WordBits](../src/Compilers/Proofs/Zephyr.ProofChecking/Verified.Words/WordBits.zcs) proves the following properties.

* `Extend` leaves the low word intact. Every extra slot contains the original most significant literal for sign extension or the pinned false literal for zero extension.
* `Concat(high, low, output)` writes the low operand followed by the high operand. Their input ranges can overlap. The exclusive destination must have exactly the combined width.
* `ShiftedLiteral` selects the original bit at each stage of a variable shift. A left shift or logical right shift pads with the pinned false literal. An arithmetic right shift pads with the sign bit. `NextDistance` doubles the distance up to the width, so a high shift bit can never wrap back to a short shift.
* `PowerOfTwo` returns an index exactly when a divisor contains a single true literal and every other bit is the false literal. A symbolic bit forces the general division circuit. For a constant unsigned divisor of `2^k`, `DivideByPowerOfTwo` removes the low `k` bits for a quotient or retains only those bits for a remainder. Both results have the original width.

The reader checks the widths and allocates the output. When an extraction selects exactly the original low word, the reader can reuse its arithmetic expression. This preserves cancellation such as `(x - y) + y == x` after a register round trip. Other extractions still select the requested bits. Parsing the operators, generating the surrounding circuit and recognizing a projection remain part of the trusted checker.

[Width tests](../tests/Zephyr.Tests/WordBitsTests.cs) exercise every supported extension, split, shift distance through saturation and constant divisor power. [Circuit tests](../tests/Zephyr.Tests/CircuitTests.cs) include extractions that shift, truncate or extend the original word.

## Evidence identifiers

[EvidenceFormat.IsDigest](../src/Compilers/Proofs/Zephyr.ProofChecking/Verified/EvidenceFormat.zcs) accepts exactly 64 lowercase hexadecimal characters. The loop invariant covers the entire prefix already consumed. [Tests](../tests/Zephyr.Tests/EvidenceFormatTests.cs) try every UTF-16 code unit and a malformed character at every position. This proof concerns the text format. Computing and authenticating digests still depend on the runtime and the review process.

## Proof integers

A [compact certificate](certificates.md#compact-certificates) stores the change between successive clause numbers or literals. [ProofEncoding.zcs](../src/Compilers/Proofs/Zephyr.ProofChecking/Verified/ProofEncoding.zcs) checks both directions of the signed conversion, including differences that wrap around at the ends of the 32-bit range. The byte writer must preserve the low seven bits and request a continuation exactly when needed. The reader must report the exact length and payload of each legal prefix, or a length of zero on truncation, overflow or a longer encoding of the same value.

[Tests](../tests/Zephyr.Tests/ProofEncodingTests.cs) exercise all 65,536 two-byte prefixes, the signed boundaries and malformed lines. The proof covers the four integer operations. Framing, size checks and base64 decoding still depend on the surrounding code and the runtime.

## Boolean gates

The checker translates each formula into a [Boolean circuit](../src/Compilers/Proofs/Zephyr.ProofChecking/BooleanCircuit.cs). A wrong translation could let the checker prove a claim about a different formula. Before writing clauses, [GateReduction.zcs](../src/Compilers/Proofs/Zephyr.ProofChecking/Verified/GateReduction.zcs) handles constants, repeated variables and opposite signs. Variable `1` is true. Negating a literal negates its truth value. The caller supplies assigned variable numbers and excludes `0` and `int.MinValue`.

* AND and XOR return a literal when they can simplify the expression. They return the sentinel `0` exactly when both operands name distinct, nonconstant variables.
* Selection returns a literal, a binary operation or a request to keep the three-input gate. Only three independent inputs can reach the last case. For example, `condition ? !no : no` becomes `condition ^ no`. The specification evaluates all eight assignments of the three input columns. The first occurrence of a variable determines its column. Aliases reuse that column and the opposite sign complements it. The result may use only a constant or an input with either sign.
* The circuit and the [proof search](../src/Compilers/CommandLine/Zephyr.CommandLine/Certificates/ProofSearch.Probes.cs) use the same rules for cache keys. The proof checks that ordering a binary pair preserves both operands. XOR uses positive inputs and inverts its output exactly when one sign changes. Making a selector positive requires swapping its alternatives when its sign changes.

For a new gate, [GateEncoding.zcs](../src/Compilers/Proofs/Zephyr.ProofChecking/Verified/GateEncoding.zcs) writes the signed variable numbers in its clauses.

The contract evaluates **every assignment to the inputs and output** at once. Each bit of a 16-bit mask represents one row. Row `i` uses bits 0, 1, 2 and 3 of `i` as the values of A, B, C and the output. A is true on the odd rows, giving `0xAAAA`. Negating a literal complements its mask. A clause accepts the union of its literals' rows. The circuit fragment accepts the intersection of its clauses' rows.

| Gate | Emitted clauses | Required set of rows |
| --- | --- | --- |
| AND | Two binary clauses and one ternary clause | `output == (A && B)` |
| XOR | Four ternary clauses | `output == (A != B)` |
| Selection | Six ternary clauses including two for agreement between B and C | `output == (A ? B : C)` |

Equality in both directions matters. The clauses must accept every valid assignment and reject every invalid one. Each emitted literal must refer to a gate input or its output. The proof allows arbitrary distinct input variables with either sign, allocated before the output. Binary gates use zero to mark the unused C input. No clause may contain zero.

The proofs cover the reductions, normalization of keys and flat literal buffers. Dispatching the selected operation, dictionary lookups, allocating variables and splitting each buffer into clauses still belong to the caller. [Reduction tests](../tests/Zephyr.Tests/GateReductionTests.cs) check all sign and alias patterns, including the largest valid literal. [Circuit tests](../tests/Zephyr.Tests/CircuitTests.cs) exercise the complete construction path. [Review deliberate mistakes](../examples/AgentCompiler/README.md#change-the-code-that-checks-proofs) to see which guarantees catch a wrong operand or a missing swap.

## Reproduce the checks

Run these commands at the repository root. The first performs the ordinary check. The second builds with proof certificates and invokes the standalone checker.

The build allows 30 seconds per compiler proof obligation on both compiler versions. Set `-p:ZephyrSelfVerificationTimeout=15000` for a 15-second limit. A timeout fails the build. The normal `zephyr verify` default remains five seconds.

```sh
project=src/Compilers/CommandLine/Zephyr.CommandLine
dotnet build "$project" -c Release -m:1 -p:RestoreLockedMode=true
dotnet build "$project" -c Release -m:1 --no-restore -p:ZephyrCertifyCompiler=true
```

`./build.sh` and `build.cmd` include certificate checking. Open `artifacts/reports/self/release/` or `artifacts/reports/self/debug/`. The report for each source group includes every method, contract hash, source location, input-domain check, per-layer obligations and CIL digest. Debug and Release can have different obligation counts. A certifying build also writes `.proof.json` and `.rup.json`. For example, check the proof of the checker's own clause rules again in a separate process.

```sh
name=Zephyr.ProofChecking
report=artifacts/reports/self/release/$name
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
  "$report.proof.json" "$report.rup.json" \
  --binary "artifacts/bin/Zephyr.CommandLine/release/$name.dll" \
  --lock "src/Compilers/Proofs/$name/Verified/contracts.lock.json"
```

The same DLL has a second proof group for [word operations](../src/Compilers/Proofs/Zephyr.ProofChecking/Verified.Words). Keeping the two archives separate lets the earlier checker verify every obligation in its plain certificate format within the original 32 MiB limit. Each archive has a distinct lock and the same assembly digest. The [integration tests](../tests/Zephyr.IntegrationTests/SelfVerificationTests.cs) match the method set in every report to its lock and reject duplicate coverage.

```sh
name=Zephyr.ProofChecking
report=artifacts/reports/self/release/$name.Words
dotnet artifacts/bin/Zephyr.ProofChecker/release/zephyr-check.dll \
  "$report.proof.json" "$report.rup.json" \
  --binary "artifacts/bin/Zephyr.CommandLine/release/$name.dll" \
  --lock "src/Compilers/Proofs/$name/Verified.Words/contracts.lock.json"
```

## Bootstrap and trust

1. The front end builds using stock Roslyn and the contract library. Its own source-map search uses attributes in ordinary C# to break the dependency cycle.
2. A small [bootstrap program](../src/Compilers/Bootstrap/Zephyr.Bootstrap/Program.cs) binds the other components' `.zcs` files with the front end. It erases specification statements and attributes before [compiling the generated C#](../eng/Zephyr.Bootstrap.targets) from `artifacts/obj/`. This keeps the checker independent of Roslyn, Zephyr.Contracts and the solver at runtime.
3. Once the CLI is available, [the build](../eng/Zephyr.SelfVerification.targets) verifies the original sources with `--all --il --binary` and the committed `contracts.lock.json` for each component. This catches changes in the code after erasure and compilation. The launcher records a successful build only after these checks pass.
4. For certifying builds the standalone checker validates the logical evidence against the binary and lock digests. On Linux x64, [CI](../.github/workflows/ci.yml) additionally builds a [pinned earlier revision](https://github.com/mgwilt/zephyr/tree/013f665070307ba977f72434cb17b60fe35f5c6b) with support for binary fields and the previous instruction readers and writer. That compiler separately extracts and proves the contracts against the new assemblies. Its checker validates the new certificates.

To repeat the cross-version check, build the CLI and `src/Tools/Zephyr.ProofChecker` in Release in a separate checkout of the reference revision. Supply the paths to both tools.

```sh
reference=/path/to/reference/artifacts/bin
dotnet build src/Compilers/CommandLine/Zephyr.CommandLine -c Release -m:1 \
  -p:ZephyrCertifyCompiler=true \
  "-p:ZephyrBaselineCompiler=$reference/Zephyr.CommandLine/release/zephyr.dll" \
  "-p:ZephyrBaselineChecker=$reference/Zephyr.ProofChecker/release/zephyr-check.dll"
```

**Scope matters.** These checks are conditional on each method's preconditions. Unverified callers still have to supply valid inputs. The parser, solver integration, full code generator, formula extraction, propagation driver, bootstrap and build configuration contain unverified code. The two compiler versions share implementation history and can share bugs. Certificate checking establishes the archived formulas within the [checker model](certificates.md). It cannot establish that the extractor selected every necessary formula or that the specification expresses the intended requirement. This is partial self-verification. There is no whole-compiler soundness theorem.

## Change a kernel

Keep the reviewed lock fixed while editing. An intentional contract change deserves a separate review of the clauses, callers and trust assumptions. The build never refreshes these locks. A reviewer can use the original lock from a trusted revision, and should inspect changes to the selection of sources and tools as closely as changes to contracts.

Try [reviewing a change to the Arm64 encoder](../examples/AgentCompiler/README.md). The [integration tests](../tests/Zephyr.IntegrationTests/SelfVerificationTests.cs) reproduce the failure modes and check that the build reports cover every locked method.
