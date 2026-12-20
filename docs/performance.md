# Verification latency and native performance

The [benchmark](../benchmarks/Zephyr.Benchmarks/Program.cs) exercises Zephyr's in-process C# proof session using [agent policies](../examples/AgentPolicies), [shared rules](../examples/AgentRules) and the [reviewed budget](../examples/AgentWorkflow/Baseline.zcs). It validates the expected proof count, reuse count and failure witness during every scenario. Run it from the monorepo root.

```sh
./build.sh -t:Build
dotnet artifacts/bin/Zephyr.Benchmarks/release/Zephyr.Benchmarks.dll 20 --jobs 4
```

The executable writes a JSON report to stdout. The argument selects the number of measured samples per scenario. A normal `./build.sh` runs a short functional check without imposing a timing threshold.

## A local run

Release build on macOS Arm64, .NET 10.0.10, 20 samples after two warm-up operations for each scenario. The first compilation and verification of 14 methods and 58 source obligations took 619 ms in this process. The same framework metadata remained available for subsequent runs. The managed scenarios include Roslyn emission and CIL verification, bringing the total to 204 obligations on the baseline. The native scenarios also compile a Linux x64 object in memory and check the instructions, with 330 obligations.

| Scenario | Checked | Reused | Median | p95 | Median managed bytes |
| --- | ---: | ---: | ---: | ---: | ---: |
| Source, reparse and verify all policies | 14 | 0 | 82.3 ms | 89.2 ms | 3,685,936 |
| Source, edit the context budget calculation | 1 | 13 | 34.8 ms | 41.6 ms | 2,828,032 |
| Source, change a requirement and recheck its caller | 2 | 12 | 34.0 ms | 41.0 ms | 2,948,256 |
| Source, reject a regression and return a witness | 1 | 13 | 29.8 ms | 36.0 ms | 2,755,168 |
| Managed, reparse and verify all policies | 14 | 0 | 84.6 ms | 89.1 ms | 5,397,336 |
| Managed, edit the context budget calculation | 1 | 13 | 19.2 ms | 33.1 ms | 3,594,768 |
| Managed, change a requirement and recheck its caller | 2 | 12 | 25.2 ms | 34.3 ms | 3,767,312 |
| Managed, reject a regression and return a witness | 1 | 13 | 25.0 ms | 27.8 ms | 3,510,440 |
| Native, reparse and verify all policies | 14 | 0 | 105.8 ms | 115.8 ms | 6,811,984 |
| Native, edit the context budget calculation | 2 | 12 | 31.7 ms | 40.0 ms | 4,142,000 |
| Native, change a requirement and recheck its caller | 2 | 12 | 30.0 ms | 37.5 ms | 4,135,616 |
| Native, reject a regression and return a witness | 1 | 13 | 24.0 ms | 26.5 ms | 3,524,616 |

A body edit to `Available` invalidates the native `Admit` proof because the lowerer inlines the helper. The managed caller can keep its proof against the same contract. The regression fails during source verification.

The unchanged case uses the same immutable compilation object and settings. Batches of 10,000 lookups measured about 20 ns (source), 17 ns (managed) and 36 ns (native) per lookup at the median. This measures only the in-memory cache hit. A saved file or a new virtual document still has to be parsed and bound. The benchmark uses nearest-rank percentiles. Allocation numbers come from the managed process and exclude native Z3 allocations.

These are local measurements. They exclude process startup, project loading, editor debouncing, network transport, writing files, evidence recording and application runtime. They cannot predict a particular project's latency. Changes to global declarations, references, directives or models can invalidate more proofs. The [verification guide](verification.md#incremental-checks-and-evidence) explains when results are reusable.

### Worker count

The tables use four workers on an Apple M3 Ultra. To compare worker counts, run the same command with `--jobs 1`, `--jobs 4` and `--jobs 8` in separate processes. These are the medians over 20 samples in each process.

| Work | One | Four | Eight |
| --- | ---: | ---: | ---: |
| Fresh source | 150.2 ms | 82.3 ms | 92.9 ms |
| Fresh source and CIL | 180.2 ms | 84.6 ms | 99.0 ms |
| Fresh source, CIL and x64 | 230.5 ms | 105.8 ms | 123.7 ms |
| Edit one source method | 19.2 ms | 34.8 ms | 34.8 ms |
| Same edit including CIL | 19.2 ms | 19.2 ms | 19.2 ms |
| Same edit including the x64 caller | 38.9 ms | 31.7 ms | 35.1 ms |

Four workers helped most when all 14 methods needed verification. A single-method proof has no work to spread between methods. Scheduling, CPU frequency and other activity can affect these short timings. A worker owns a separate solver context, so higher concurrency can also increase peak memory. See [scheduling](verification.md#scheduling).

## Proof replay

Use the [replay benchmark](../benchmarks/Zephyr.Benchmarks/ReplayBenchmark.cs) to measure the cost of rechecking an archive. Run from the repository root after `./build.sh -t:Build`.

```sh
dotnet artifacts/bin/Zephyr.Benchmarks/release/Zephyr.Benchmarks.dll 5 --jobs 4 \
  --replay artifacts/bin/Zephyr.CommandLine/release/zephyr.dll
```

The benchmark builds one Linux x64 object and one evidence file from [AgentTelemetry](../examples/AgentTelemetry) with its contract lock. Each sample launches a new CLI process and includes loading the files, verifying the source, CIL and instructions, comparing every archived query and solving each again in its own context. Both settings get a warm-up run. The order alternates across samples. The benchmark rejects reused proofs and changes in obligation count.

On an Apple M3 Ultra running .NET 10.0.10 on macOS Arm64, the Release build generated 1,106 obligations and 2,947,972 bytes of evidence. Median wall time across five samples fell from **8.55 s** with one worker to **5.48 s** with four. The policy has two verified methods and two model functions. Distributing individual replay queries helps when one of them accounts for most of the work. These timings depend on the policy, solver, processor and available memory. Use `--jobs 1` for a serial run.

## Saved-file feedback

The [watch benchmark](../benchmarks/Zephyr.Benchmarks/WatchBenchmark.cs) runs three local CLI processes in turn. It replaces a file in a temporary copy of the same 14-method policy set and waits for the complete JSON report. It checks the number of reused methods and, for compiled outputs, reads the artifact and requires its bytes to change on every edit.

```sh
dotnet artifacts/bin/Zephyr.Benchmarks/release/Zephyr.Benchmarks.dll 20 \
  --watch artifacts/bin/Zephyr.CommandLine/release/zephyr.dll
```

The same machine with macOS file notifications enabled measured these latencies for 20 saves after two warm-ups. Initial time includes process startup, cold compilation and the first report. Each save includes detection, reloading, verifying the change, publishing any output and receiving the next report.

| Watch output | Initial | Median save | p95 save |
| --- | ---: | ---: | ---: |
| Source report | 756 ms | 65.2 ms | 75.0 ms |
| Checked DLL | 894 ms | 66.7 ms | 79.9 ms |
| Linux x64 object and header | 875 ms | 82.1 ms | 94.2 ms |

Notifications can be delayed or unavailable. In a separate sandbox run without delivered events, consecutive saves took 57.1, 63.7 and 86.9 ms at the median. The fallback interval grows with rescan cost and doubles during inactivity. A first edit after an idle interval on a filesystem that drops events can take an additional second.

## Native kernels

Run `./eng/benchmark-native.sh` on Arm64 macOS or x64 or Arm64 Linux. Set `CC` to select the C compiler. The script verifies the kernels, builds the object and header, compiles the [C reference](../benchmarks/Native/kernels.c) at `-O3`, then runs a [C driver](../benchmarks/Native/throughput.c) in a separate translation unit. It checks the per-run checksums and the full destination of the copy. `--smoke` runs a short functional comparison.

The table gives median nanoseconds **per call** on the same Apple M3 Ultra with Apple Clang 21.0.0 and no link-time optimization. Each sample is a batch of 100,000 to eight million calls. The driver discards one warm-up pair, measures 11 pairs and alternates the order. Both implementations use the same indirect C call sites. Lower times are better.

| Work | Zephyr | C |
| --- | ---: | ---: |
| Reserve a bounded request | 0.777 | 0.780 |
| Schedule a prefix of 16 estimates, varying budget | 8.318 | 5.476 |
| Find the last byte of 512 | 10.390 | 135.740 |
| Find a newline in positions 0 to 46 of a longer batch | 1.725 | 7.395 |
| Scan 512 bytes for an absent delimiter | 10.660 | 134.620 |
| Count completed lines in 512 bytes | 8.090 | 31.200 |
| Sum 256 unsigned token counts into a signed 64-bit total | 14.085 | 9.080 |
| Copy 512 disjoint bytes | 7.945 | 5.675 |

The [vectorized searches and count](native.md#vectorized-loops) beat these particular C loops. Clang generated faster code for scheduling, summation and copying. The reference search is an early-exit loop. A tuned library such as `memchr` can make a different comparison. These small, repeatedly accessed inputs fit in cache. The timings exclude verification, linking, managed pinning, runtime guards, JSON parsing, I/O and any actual tool activity. They do not measure the speed of an agent or predict general compiler performance.

## What affects a proof

The [arithmetic model](../src/Compilers/Verification/Zephyr.Verification/Symbolic/Arithmetic.cs) can retain a widened result for later expressions on a path where overflow has been ruled out. A conditional retains this fact only under the same selection that chose its checked value. An unchecked operation still has the exact fixed-width C# result. For additions, subtractions and negations a [linear integer reduction](verification.md#from-source-to-obligations) models signed wraparound explicitly. The verifier also tries that reduction for indexed loop invariants. For [prefix copies](../examples/Buffers/Copy.zcs), the induction step checks how a write at the cursor affects an arbitrary earlier position. A [regression test](../tests/Zephyr.Tests/LinearArithmeticTests.cs) checks that the linear proof succeeds and that removing buffer separation still produces a counterexample. Independent evidence replay checks the original bit-vector formulas and can be slower than local verification. The [solver adapter](../src/Compilers/Verification/Zephyr.Verification/Symbolic/Prover.cs) uses a [bit-vector tactic](https://microsoft.github.io/z3guide/docs/strategies/tactics/) for eligible scalar overflow checks and independent preprocessing for selected quantified slice goals. Every accepted safety or functional obligation requires an unsatisfiable negation. A speculative simplification that fails to prove a goal falls back to checking the original assumptions. A timeout remains a verification failure.
