using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Tools;
using Zephyr.Verification;

namespace Zephyr.Mcp;

/// <summary>Tools consume complete virtual documents. No supplied name is resolved on the host.</summary>
internal sealed class VerificationTools : IDisposable
{
    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly VerificationSession _edits = new();

    [Description("Prove contracts and safety for complete .cs or .zcs documents. Inspect success, diagnostics, " +
        "original source spans and input witnesses. A failed proof is a valid response with success=false.")]
    public Task<CallToolResult> VerifyAsync(
        [Description("One or more virtual source documents. Include all verified dependencies.")] VirtualSource[] sources,
        CancellationToken cancellationToken,
        [Description("Previously reviewed zephyr.contracts/v1 object, supplied separately from the candidate.")] JsonElement? contractLock = null,
        [Description("Also verify emitted CIL, including supported buffer operations and sequential loops.")] bool checkIl = false,
        [Description("Reject any ordinary method declaration missing verification.")] bool requireAll = true,
        [Description("Also check native output in memory for linux-arm64, osx-arm64 or linux-x64. Includes CIL.")] string? nativeTarget = null,
        [Description("Return individual checks, layers and original source locations.")] bool includeObligations = false,
        [Description("Validate a standalone Linux command for a Linux nativeTarget. Requires a total byte Main(ReadOnlySpan<byte>).")]
        bool nativeExecutable = false,
        [Description("Use checked integral arithmetic by default, as with --checked.")] bool checkedArithmetic = false) =>
        RunAsync(token =>
        {
            var options = new VerificationOptions
            {
                CheckIntermediateLanguage = checkIl,
                NativeExecutable = nativeExecutable,
                RequireAll = requireAll,
                NativeTarget = nativeTarget == null ? null : NativeTargets.Parse(nativeTarget)
            };
            ContractLock? baseline = ReadLock(contractLock);
            VerificationResult result = _edits.Verify(Compile(sources, checkedArithmetic), options, baseline, token);
            string target = options.NativeTarget is { } platform ? NativeTargets.VerificationLayers(platform) :
                checkIl ? "csharp+cil" : "csharp";
            return Report(result, target, options.NativeTarget, includeObligations);
        }, cancellationToken);

    [Description("Check whether two complete sets of methods have identical contracts, return values and memory effects. " +
        "Use the reviewed implementation as baseline. Both revisions must fit the CIL subset.")]
    public Task<CallToolResult> CompareAsync(VirtualSource[] baseline, VirtualSource[] candidate,
        CancellationToken cancellationToken,
        [Description("Optional reviewed lock for the unchanged interface.")] JsonElement? contractLock = null,
        [Description("Use checked integral arithmetic by default on both sides.")] bool checkedArithmetic = false,
        [Description("Include individual candidate and comparison obligations.")] bool includeObligations = false) =>
        RunAsync(token =>
        {
            ContractLock? reviewed = ReadLock(contractLock);
            VerificationResult comparison = new ZephyrVerifier().Compare(Compile(baseline, checkedArithmetic),
                Compile(candidate, checkedArithmetic), new VerificationOptions { RequireAll = true }, token);
            return Report(reviewed?.Enforce(comparison) ?? comparison, "equivalence", includeObligations: includeObligations);
        }, cancellationToken);

    [Description("Prove a proposed contract change preserves previously valid calls, guarantees and effects. " +
        "Supply both complete source sets. An allowed outcome witness describes what the new contract permits.")]
    public Task<CallToolResult> RefineAsync(VirtualSource[] baseline, VirtualSource[] candidate,
        CancellationToken cancellationToken,
        [Description("Optional reviewed zephyr.contracts/v1 object checked against the baseline.")] JsonElement? contractLock = null,
        [Description("Check the candidate's emitted CIL too.")] bool checkIl = false,
        [Description("Return individual checks including refinement obligations.")] bool includeObligations = false,
        [Description("Use checked integral arithmetic by default on both sides.")] bool checkedArithmetic = false) =>
        RunAsync(token =>
        {
            ContractLock? reviewed = ReadLock(contractLock);
            VerificationResult refinement = new ZephyrVerifier().Refine(Compile(baseline, checkedArithmetic),
                Compile(candidate, checkedArithmetic), new VerificationOptions { RequireAll = true, CheckIntermediateLanguage = checkIl },
                reviewed, token);
            return Report(refinement, checkIl ? "refinement+cil" : "refinement", includeObligations: includeObligations);
        }, cancellationToken);

    private static ContractLock? ReadLock(JsonElement? contractLock)
    {
        if (!contractLock.HasValue)
        {
            return null;
        }

        ContractLock baseline = contractLock.Value.Deserialize<ContractLock>(s_json) ??
            throw new ArgumentException("Expected a Zephyr contract lock.");
        baseline.Validate();
        return baseline;
    }

    [Description("Extract a candidate contract lock from a verified source set for independent review. " +
        "Never replace a reviewed lock with one derived from an unreviewed edit.")]
    public Task<CallToolResult> ContractsAsync(VirtualSource[] sources, CancellationToken cancellationToken,
        [Description("Use checked integral arithmetic by default, as with --checked.")] bool checkedArithmetic = false) =>
        RunAsync(token =>
        {
            VerificationResult result = new ZephyrVerifier().Verify(Compile(sources, checkedArithmetic),
                new VerificationOptions { RequireAll = true }, token);
            return result.Success ? Response(new { success = true, contractLock = ContractLock.Create(result) })
                : Report(result, "csharp");
        }, cancellationToken);

    [Description("Explain a Zephyr ZPH diagnostic code and suggest a repair.")]
    public static CallToolResult Explain(string code)
    {
        try
        {
            ArgumentException.ThrowIfNullOrEmpty(code);
            return Response(new { code, explanation = DiagnosticHelp.Explain(code) });
        }
        catch (ArgumentException error)
        {
            return Invalid(error.Message);
        }
    }

    private static ZephyrCompilation Compile(VirtualSource[] sources, bool checkedArithmetic)
    {
        const int MaxCharacters = 512 * 1024;
        if (sources == null || sources.Length is < 1 or > 32)
        {
            throw new ArgumentException("Submit 1 to 32 virtual source files.");
        }

        var documents = new List<SourceDocument>(sources.Length);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int remaining = MaxCharacters;
        foreach (VirtualSource source in sources)
        {
            if (source == null || source.Text == null || string.IsNullOrWhiteSpace(source.Path) ||
                source.Path.Length > 240 || source.Path.Any(char.IsControl) ||
                source.Path.IndexOfAny([':', '\\']) >= 0 || source.Path.Split('/').Any(p => p is "" or "." or "..") ||
                !(source.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                  source.Path.EndsWith(".zcs", StringComparison.OrdinalIgnoreCase)) || !paths.Add(source.Path))
            {
                throw new ArgumentException("Supply source text and a unique relative .cs or .zcs name for every document.");
            }

            if (source.Text.Length > remaining)
            {
                throw new ArgumentException("Reduce the source set to at most 524288 UTF-16 code units.");
            }

            remaining -= source.Text.Length;
            documents.Add(SourceDocument.Parse(source.Path, source.Text));
        }

        return ZephyrCompilation.Create(documents.OrderBy(d => d.Path, StringComparer.Ordinal),
            options: ZephyrCompilation.CreateOptions(checkOverflow: checkedArithmetic));
    }

    private async Task<CallToolResult> RunAsync(Func<CancellationToken, CallToolResult> operation, CancellationToken caller)
    {
        await _gate.WaitAsync(caller);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(caller);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            return await Task.Run(() => operation(timeout.Token), timeout.Token);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            return Invalid("Verification exceeded 30 seconds. Submit a smaller set of related methods.");
        }
        catch (Exception error) when (error is ArgumentException or JsonException or Microsoft.Z3.Z3Exception)
        {
            return Invalid(error.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static CallToolResult Report(VerificationResult result, string target,
        NativeTarget? nativeTarget = null, bool includeObligations = false) =>
        Response(AgentReport.Create(result, target, nativeTarget, includeObligations));

    private static CallToolResult Invalid(string message) => Response(new { success = false, error = message }, isError: true);

    private static CallToolResult Response(object value, bool isError = false)
    {
        JsonElement json = JsonSerializer.SerializeToElement(value, s_json);
        return new CallToolResult
        {
            IsError = isError,
            StructuredContent = json,
            Content = [new TextContentBlock { Text = json.GetRawText() }]
        };
    }

    public void Dispose() => _gate.Dispose();
}
