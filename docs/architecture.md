# Architecture and design decisions

Zephyr applies verification to a selected part of a .NET application. Ordinary C# can own networking, storage and the user interface. Put the decisions those effects depend on in verified methods. A [tool host](../examples/AgentHost) can authenticate a request, call the checked policy and commit an approved charge. The policy proof is conditional on the host supplying accurate inputs and making the update atomically.

## How a method reaches the processor

1. The [front end](../src/Compilers/CSharp/Zephyr.CSharp) lowers `.zcs` into C# with source maps. Roslyn binds names, operators, overloads and types for both input languages. The [analyzer and generator](../src/Analyzers/Zephyr.Analyzers) provide early feedback and generate public wrappers. Using published APIs lets normal projects keep the .NET SDK. A separate front end owns the syntax that a [source generator](https://github.com/dotnet/roslyn/blob/main/docs/features/source-generators.md) cannot add to C#.
2. [Conditional methods](https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.conditionalattribute) let Roslyn type-check specifications and omit the calls and their arguments from emitted code. Zephyr retains the bound operations for proof. In [CopyPrefix](../examples/Buffers/Copy.zcs), the caller establishes length and separation, and the implementation must copy the input while preserving the suffix. [DuplicateFirstHalf](../examples/Buffers/Duplicate.zcs) proves the two slices are disjoint even though they share storage.
3. The [verifier](verification.md) reasons about the method and every selected caller. It can also read the actual managed assembly, check the public wrapper, and compare compiled paths with source paths. A managed proof ends at CIL. The CLR, JIT and unverified host remain trusted.
4. The [native backend](native.md) takes responsibility for selected transformations, including vectorization. Zephyr checks the resulting instructions after emission. The assumptions for a relocatable library differ from those for a standalone Linux command. The linker, operating system and CPU remain outside the validator.
5. [Review locks](agents.md) preserve the agreed interface. [Proof archives and certificates](certificates.md) let another process replay the work or check the logical results. Extraction, solver search and checking are distinct stages. A certificate cannot repair a mistaken specification or a mistranslated operation.

## Applying the same checks to Zephyr

The compiler uses a [two-stage build](self-verification.md) to verify selected parts of its own implementation. The first stage can compile the language before the proof engine exists. Once the CLI is built, it checks the original specifications against the actual DLLs. The standalone checker has no runtime dependency on the compiler, Roslyn or Z3.

## Influence of Rattle

[Anthropic's Rattle](https://github.com/anthropics/rattle/tree/3237c1496bb7566637d2bacf51c67d8c984d4e56) is a research preview. Its [program logic](https://github.com/anthropics/rattle/tree/3237c1496bb7566637d2bacf51c67d8c984d4e56/rattle/logic/semantics) and [backend refinement work](https://github.com/anthropics/rattle/tree/3237c1496bb7566637d2bacf51c67d8c984d4e56/rattle/compiler/backend/refinement) inspired the separation between the caller's obligations, the implementation proof and the target-code check. Its [threat model](https://github.com/anthropics/rattle/blob/3237c1496bb7566637d2bacf51c67d8c984d4e56/rattle/docs/THREAT_MODEL.md) makes the trusted boundary part of the result.

Zephyr implements a different proof system. It uses Roslyn operations, symbolic execution, bit-vector obligations and translation validation of particular outputs. It has no general dependent type theory or mechanized proof that the verifier or backend is sound. Its named refinements and proof-only procedures are deliberately limited to the [supported language](language.md). Rattle and its proof assistant are research references with no build dependency.

The project takes two other ideas from this research. A candidate optimization should be checked against an independently reviewed specification, as illustrated by [Rattle's zlib implementations](https://github.com/anthropics/rattle/tree/3237c1496bb7566637d2bacf51c67d8c984d4e56/rattle/examples/zlib). And developer feedback time and program throughput deserve [separate measurements](performance.md). A fast edit loop does not justify silently omitting obligations before publication.

Other useful reference points are [Microsoft Research's Spec#](https://www.microsoft.com/en-us/research/publication/the-spec-programming-system-an-overview/) for contracts in C# and [LeanCIL](https://github.com/NethermindEth/LeanCIL/blob/c0e6d185186cccf398ba25e630d18fcc25e82624/Examples/Proofs/SpanAllZero.lean) for proof directly over managed instructions.
