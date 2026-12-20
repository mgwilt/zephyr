# Zephyr for C#

Zephyr verifies opt-in static C# methods at build time. Compilation requires .NET 10
and a supported native Z3 runtime. This is an experimental verifier for
sequential code with integral, Boolean, array and span values.

* Add **Zephyr.Sdk** to a project for MSBuild verification of C# and `.zcs`
  files, editor diagnostics and checked entry points. This includes the contracts.
* Install **Zephyr.CommandLine** as a dotnet tool for `zephyr verify`,
  `zephyr compare`, `zephyr refine`, `zephyr lock`, `zephyr native` and `zephyr replay`. Run `zephyr --help`.
* Install **Zephyr.ProofChecker** for `zephyr-check E C`. It checks the
  formulas in a trusted evidence archive without Roslyn or Z3. Generate the
  files with `--evidence E --certificate C` or set `ZephyrEvidenceFile` and
  `ZephyrCertificateFile` in an SDK project. Supply any recorded binary,
  bindings and lock. See `zephyr-check --help`.
* Install **Zephyr.Mcp** as a dotnet tool for a read-only `zephyr-mcp` stdio
  server. Agents submit virtual source documents for verification in memory.
* **Zephyr.Contracts** alone supplies the specification API. It does not run
  verification. Specification calls are erased during compilation.

Save this example as `Quota.zcs` in an SDK-enabled project.

```csharp
using Zephyr;

public static partial class Quota
{
    [Total, NoAlloc, CheckedEntryPoint]
    private static verified int Spend(int left, int cost)
        requires cost >= 0 && cost <= left;
        ensures result == left - cost;
        ensures result >= 0;
        => left - cost;
}
```

Ordinary code can call `Quota.SpendChecked(left, cost)`. The generated wrapper
rejects an invalid cost before calling the private method. Only the kernel
runs under the verified precondition. Source verification trusts Roslyn,
Zephyr's lowering and logic, the solver and .NET execution. Optional CIL
checking covers selected scalar methods, buffer operations and sequential loops.
For supported Arm64 and Linux x64 kernels, `zephyr native` emits a checked relocatable
object and a C header. Use `--bindings Kernels.g.cs` for checked .NET callers
or choose `ZephyrMode` of `Native` with `ZephyrNativeCompile` items in the SDK.
Generated guards, linking and interop remain trusted. No check covers the entire process.
