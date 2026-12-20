using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tools;

/// <summary>
/// The CLI and MCP expose the same compact view. Keep all diagnostics,
/// witnesses and review changes. Only expand the individual proof steps
/// when requested. The CLI's on-disk report always keeps the full detail.
/// </summary>
internal static class AgentReport
{
    internal sealed record Counts(int Methods, int Lemmas, int Reused, int Obligations, int Errors)
    {
        public static Counts From(VerificationResult result) =>
            new(result.Methods.Length, result.Methods.Count(m => m.IsLemma), result.Methods.Count(m => m.Reused),
                result.Methods.Sum(m => m.Obligations.Length), result.Diagnostics.Length);
    }

    internal static object Create(VerificationResult result, string target, NativeTarget? nativeTarget,
        bool includeObligations = false, object? files = null) => new
        {
            schema = "zephyr.agent/v1",
            result.Success,
            target,
            nativeTarget = nativeTarget?.ToString(),
            nativeObjectSha256 = result.NativeObject?.EntryPoint == null ? result.NativeObject?.Sha256 : null,
            nativeExecutableSha256 = result.NativeObject?.EntryPoint != null ? result.NativeObject.Sha256 : null,
            nativeEntryPoint = result.NativeObject?.EntryPoint,
            nativeSymbols = result.NativeObject?.Symbols,
            files,
            statistics = Counts.From(result),
            result.Diagnostics,
            methods = result.Methods.Select(m => new
            {
                m.Method,
                m.Location,
                m.IsLemma,
                m.Verified,
                m.Reused,
                m.ContractHash,
                m.ReviewedChange,
                m.Dependencies,
                m.CilSha256,
                m.GuardSha256,
                m.Arm64Sha256,
                m.X64Sha256,
                checks = includeObligations ? m.Obligations.AsEnumerable() : null,
                obligations = m.Obligations.Length
            })
        };
}
