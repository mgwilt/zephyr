# Build and integration

## Repository commands

The [CI workflow](../.github/workflows/ci.yml) runs the managed suite on Linux x64, Linux Arm64, macOS Arm64 and Windows x64. A separate native job on each Unix host verifies all three object formats and runs the matching C client. The Linux jobs also run their own architecture's standalone executable. These jobs can run concurrently because the native tests build the compiler directly from the same checkout.

The root [SDK selection](../global.json), [build defaults](../Directory.Build.props) and [central package versions](../Directory.Packages.props) apply to all projects. Each project has a NuGet lock file. A normal build uses locked restore, treats warnings as errors and places outputs under `artifacts`. No global tools or Git submodules are required.

```sh
./build.sh                         # Release restore, build, test, example runs and pack
./build.sh -t:Build                # Restore and build only
./build.sh -t:Test -p:Configuration=Debug
./build.sh -t:Format               # Verify formatting without changing files
./eng/test-packages.sh             # Isolated local consumers after a Release pack
./eng/test-native.sh               # Emit and replay all three native targets
```

The same build targets work with `build.cmd` or `dotnet msbuild eng/Build.proj`. When intentionally changing dependencies, update the central versions, run `dotnet restore Zephyr.slnx` and review the changed project lock files. The solution also works with ordinary `dotnet build`, `dotnet test` and `dotnet pack`. The [VS Code client](editor.md) is packaged separately using Node.js.

Building the CLI [checks its own verified methods](self-verification.md) against the compiled DLLs and committed contracts. The repository build also produces and checks certificates under `artifacts/reports/self/`. Use `-p:ZephyrCertifyCompiler=true` to include those certificates in a direct `dotnet build`.

## Local NuGet packages

A Release pack creates a feed under `artifacts/package/release/`. These packages are built locally. No publication is required.

| Package | Use |
| --- | --- |
| `Zephyr.Sdk` | Project integration, contract library, analyzer, wrapper generator, dialect lowering and verification gate |
| `Zephyr.CommandLine` | Standalone `zephyr` dotnet tool |
| `Zephyr.ProofChecker` | Standalone `zephyr-check` [certificate tool](certificates.md) with no compiler or solver dependency |
| `Zephyr.Mcp` | Standalone `zephyr-mcp` stdio tool |
| `Zephyr.Contracts` | Specification API only. Use the SDK for a project that requires build verification |

Install the three tools in a local directory from the repository root.

```sh
dotnet tool install Zephyr.CommandLine --version 0.1.0 --tool-path artifacts/tools --add-source artifacts/package/release
dotnet tool install Zephyr.ProofChecker --version 0.1.0 --tool-path artifacts/tools --add-source artifacts/package/release
dotnet tool install Zephyr.Mcp --version 0.1.0 --tool-path artifacts/tools --add-source artifacts/package/release
artifacts/tools/zephyr --version
```

For a separate .NET 10 project, put the SDK in its project file. Add the local feed to that project's NuGet configuration, or pass `--source /absolute/path/to/zephyr/artifacts/package/release` to `dotnet restore` along with any sources required by the other dependencies. When iterating on a package with the same version, use a fresh `NUGET_PACKAGES` directory to avoid reusing a previously restored copy.

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ZephyrVerifyIL>true</ZephyrVerifyIL>
    <ZephyrReportFile>$(BaseIntermediateOutputPath)verification.json</ZephyrReportFile>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Zephyr.Sdk" Version="0.1.0" />
  </ItemGroup>
</Project>
```

Place the [README example](../README.md) in `Budget.zcs` beside the project and run `dotnet build`. For local monorepo development use the [in-tree targets](../eng/Zephyr.Local.targets) as shown in [CheckedBoundary](../examples/CheckedBoundary/CheckedBoundary.csproj). Avoid adding a separate contracts package to an SDK consumer.

### Build behavior

Before `CoreCompile` the SDK records the source list, resolved references, output kind, assembly name, overflow setting and preprocessor symbols. It translates `.zcs` into generated C# under the intermediate directory. After compilation it runs verification as a separate process. An error stops the build, even on an incremental build or with `RunAnalyzers=false`. A failed build can still leave intermediate files or outputs from an earlier build. Publish only after the current command returns success.

| Property | Default | Behavior |
| --- | --- | --- |
| `EnableDefaultZephyrItems` | `true` | Include `**/*.zcs` respecting default SDK exclusions. Additional files use `<ZephyrCompile Include="…"/>` |
| `ZephyrRequireAll` | `false` | Require verification on every ordinary method declaration in input documents |
| `ZephyrExport` | `false` | Check CIL and write the library source and compiler settings to `NAME.dll.zephyr.json` |
| `ZephyrVerifyIL` | `false` | Validate the actual intermediate assembly. Every verified method must fit the CIL subset |
| `ZephyrLockFile` | Unset | Compare against the specified reviewed lock |
| `ZephyrReportFile` | Unset | Save the JSON result for the current run |
| `ZephyrEvidenceFile` | Unset | Save replayable evidence after success |
| `ZephyrCertificateFile` | Unset | Require a [checked proof](certificates.md) of every query in `ZephyrEvidenceFile`. Enables verification of the intermediate assembly in managed mode |
| `ZephyrJobs` | Up to four | Maximum concurrent method checks. Set to `1` for a serial build |
| `ZephyrTimeout` | `5000` | Per-query solver budget in milliseconds. Certificate search gets the same time limit separately |

The targets intentionally skip design-time builds. Analyzer diagnostics in the editor do not establish a successful build. The independent verifier runs its own checked-entry generator. Other source generators, custom compiler plugins, differences in language version and project-specific settings outside the recorded request can cause mismatches. Keep the verified closure explicit. Use the actual CIL check where supported.

### Verified project references

The [policy project](../examples/AgentLibraries/Policy/AgentPolicy.csproj) opts in with `<ZephyrExport>true</ZephyrExport>`. Both projects use the SDK. Set metadata on the [consumer's](../examples/AgentLibraries/Runner/AgentRunner.csproj) ordinary project reference.

```xml
<ItemGroup>
  <ProjectReference Include="../Policy/AgentPolicy.csproj" ZephyrVerified="true" />
</ItemGroup>
```

The SDK passes the implementation from `ReferencePath` to Zephyr separately from the [compiler reference assemblies](https://github.com/dotnet/msbuild/blob/main/src/Tasks/Microsoft.Common.CurrentVersion.targets). For a prebuilt DLL, use a normal `Reference` and a `ZephyrLibrary` item pointing to the implementation. Supply every verified dependency, including transitive libraries. Give each assembly a unique name and keep the original DLL filename. Both sides automatically enable CIL verification.

**Export includes full source text, local paths and build settings.** Keep the companion file private to the build. The SDK places it alongside the producer's intermediate and output DLLs and does not add it to the consuming program's published files. Inspect any custom packaging rules before sharing artifacts.

The [standalone workflow](../examples/AgentLibraries/README.md) uses `build --export` or `verify --binary Policy.dll --export`, then `--library Policy.dll` once per dependency. Use the same switch with `lock`, `compare`, `refine` and `replay`. Use a consistent set of framework and contract binaries across the graph. A project built with reference packs can have different reference digests than a standalone CLI invocation. The CLI leaves deployment of referenced DLLs to the application. Verified references currently target managed builds and require a fresh verification run for each change.

### Native projects

In an application targeting .NET 10, use the same SDK package and add the following project settings. The [native client](../examples/NativeClient/NativeClient.csproj) uses in-tree imports instead of a package.

```xml
<PropertyGroup>
  <ZephyrMode>Native</ZephyrMode>
  <ZephyrNativeTarget>linux-arm64</ZephyrNativeTarget>
  <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
</PropertyGroup>
<ItemGroup>
  <ZephyrNativeCompile Include="Kernels/*.zcs" />
</ItemGroup>
```

The [native build target](../src/Build/Zephyr.Sdk/tools/Zephyr.Native.targets) treats all listed kernels as one standalone library. Every kernel must pass source, CIL and machine-code verification. The generated [managed bindings](native.md#calling-a-kernel-from-net) are compiled into the application. The application itself is outside the verified set. All project dialect files must be listed as `ZephyrNativeCompile` items. The separate compilation uses the host framework and contracts, the project's overflow setting, and any specified `ZephyrTimeout`, `ZephyrJobs`, `ZephyrLockFile`, `ZephyrReportFile`, `ZephyrEvidenceFile` and `ZephyrCertificateFile`.

The target defaults to `RuntimeIdentifier` or the SDK host identifier. Supported values are `osx-arm64`, `linux-arm64` and `linux-x64`. The object, header and bindings appear under `$(IntermediateOutputPath)zephyr-native/`. On a matching host, `ZephyrNativeLink` defaults to `true`. The target calls `cc`, configurable with `ZephyrNativeCompiler`, and includes the resulting shared library in build and publish outputs. Cross builds generate and verify the object and bindings without linking by default. Use a matching linker and supply the library on the target machine.

## CLI reference

```sh
./zephyr --help
./zephyr lower examples/AgentWorkflow/Repair.zcs
./zephyr verify examples/Buffers --report artifacts/buffers.json
./zephyr verify examples/Counterexamples/Arithmetic.zcs --format sarif
./zephyr watch examples/AgentPolicies --all --json
```

Directory inputs recurse over `.cs` and `.zcs`. Hidden, build, dependency and linked subdirectories are skipped. The CLI does not load a `.csproj` or execute user MSBuild targets. Standalone compilation uses framework assemblies from the host .NET installation and the local contract library. Supply `--exe` for a standalone console entry point, `--define NAME` for each conditional symbol, and `--checked` for a checked arithmetic default. The MSBuild path uses the captured project references instead.

| Command | Purpose |
| --- | --- |
| `verify INPUT...` | Source check, optionally including `--il`, `--target` or a reviewed `--lock` |
| `build INPUT... -o NAME.dll` | Verify before writing a managed library, or a console program with `--exe` |
| `native INPUT... --exe --target linux-x64 -o NAME.elf` | Emit a [standalone policy command](native.md#standalone-linux-commands) for Linux x64 or Arm64 |
| `native INPUT... --target TARGET -o NAME.o` | Verify and write a [native object](native.md) plus C header. Add `--bindings NAME.g.cs` for checked .NET entry points |
| `compare BEFORE AFTER` | Check a proposed edit against the original return values and memory effects in the CIL subset |
| `refine BEFORE AFTER` | Prove that [existing contracts](agents.md#review-intentional-contract-changes) still hold. `--lock` checks BEFORE and `--il` validates AFTER against its own C# |
| `lock INPUT... -o FILE` | Create a proposed contract lock after verification |
| `replay INPUT... --evidence FILE` | Re-extract, compare and replay each obligation |
| `replay --compare BEFORE AFTER --evidence FILE` | Repeat a [behavior comparison](certificates.md#check-a-two-revision-review) and replay both revisions |
| `replay --refine BEFORE AFTER --evidence FILE` | Recheck both implementations and the compatibility of their contracts |
| `watch INPUT...` | Recheck edits until interrupted. Add `-o` to write the last verified DLL, native object or executable |
| `lsp` | Serve open [editor buffers](editor.md) over standard input and output |
| `lower INPUT.zcs [-o FILE.cs]` | Inspect C# lowering without verification |
| `explain CODE` | Print advice for a Zephyr diagnostic |

Use `--json`, `--format sarif`, `--report FILE` or `-v` for detailed results. The default path budget is 256 branch splits per method per verification layer. The same limit applies separately to model expansions. Checking the same model in CIL starts with a fresh allowance. Change the limit with `--max-paths N`. `--timeout N` limits each solver check in milliseconds. `--jobs N` limits how many methods Zephyr verifies concurrently. During [solver replay](verification.md#scheduling) the same limit applies to individual queries, including those from a single method. The default is the smaller of four and the available processor count. With multiple MSBuild projects already running in parallel, a smaller value can reduce peak memory. Exit codes are 0 for success, 1 for rejected verification, 2 for invalid input or tool failures, and 130 for cancellation.

## Watch a working copy

```sh
./zephyr watch examples/AgentPolicies --all --json -o artifacts/Policies.dll
./zephyr watch examples/AgentLabel --target linux-x64 --exe -o artifacts/label.elf
```

Run one command in a dedicated terminal. `watch` performs an initial verification. Filesystem events trigger a rescan after adjacent saves have settled, and periodic content checks cover missed events. The CLI watches the source set, reviewed lock, imported DLLs and their companions. It checks for edits again before publishing the result. Each `--json` line describes one completed check or input error. Interrupt with Ctrl+C.

With no output path, `watch` checks source by default. Add `--il` to include managed instructions. Writing a DLL always checks CIL. Add `--export` to produce a [library companion](#verified-project-references) as well. With `--target`, use `-o NAME.o` for an object and header or `--exe -o NAME.elf` for a Linux command. Generate managed native bindings separately with `native`. See [proof reuse](verification.md#incremental-checks-and-evidence) and [local timings](performance.md).

Only a successful check can replace a previous binary. Generated files can outlast the input revision, and publishing multiple files is not transactional. Wait for a current success report before consuming the files. Use a fresh check on a stable checkout before release.

## Evidence and replay

Add `--certificate FILE` alongside `--evidence FILE` on `verify`, `build`, `native`, `watch`, `compare`, `refine` or `replay` to require a [certificate](certificates.md) for every obligation. When emitting or supplying a managed binary this enables `--il`. The standalone `zephyr-check` tool checks the formulas without invoking Z3. An ordinary replay checks the archive against the current inputs. Use both in a review that requires independent proof checking and fresh extraction.

```sh
p=examples/AgentWorkflow
./zephyr build "$p/Repair.zcs" --il --lock "$p/contracts.lock.json" \
  -o artifacts/Budget.dll --evidence artifacts/budget.proof.json
./zephyr replay "$p/Repair.zcs" --il --lock "$p/contracts.lock.json" \
  --binary artifacts/Budget.dll --evidence artifacts/budget.proof.json
```

Use the same working directory, source paths, compiler settings, runtime references, verification target and tool binaries. Reproduce the original `--all`, `--il`, `--target`, `--checked`, `--define` and `--lock` options. Archives record the exact decoded text of the reviewed lock by digest, so preserve whitespace and line endings. Regenerate older archives after reviewing the inputs. Solver timeouts, path budgets and worker counts are execution limits and may be adjusted when replaying. Use `--jobs 1` to run both extraction and replay serially.

`compare` and `refine` take one source file or directory per revision, in reference then candidate order. Give both the same defines, settings and verified libraries. Add `-o NAME.dll` to emit the CIL-checked candidate on success. Use `--binary NAME.dll` on replay to compare every byte with a fresh candidate emission. The basename sets the assembly name. A source-only `refine` needs neither option. Two-revision review applies to managed source inputs. Verify native outputs or project assemblies in a separate invocation.

Include `--binary` if the archive was bound to a file. Source-only managed builds compare that artifact with a deterministic fresh emission. `--il` reads the supplied trusted build's actual method bodies. For a project build with `ZephyrVerifyIL` and `ZephyrEvidenceFile` enabled, use the generated `…/zephyr/inputs.txt` as `--build-request` in place of source arguments and supply the intermediate DLL via `--binary`. The [package test](../eng/test-packages.sh) demonstrates this.

Archives can contain source paths, identifiers and logical expressions. Treat them like source code. Replay validates inputs against freshly extracted formulas before parsing those formulas in a new solver. This catches stale or edited evidence within the [trusted toolchain](verification.md).
