using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Zephyr.CSharp;
using Zephyr.Native;

namespace Zephyr.Verification;

public sealed record VerificationOptions
{
    public static int DefaultParallelism { get; } = Math.Min(4, Environment.ProcessorCount);

    /// <summary>Maximum simultaneous method checks. Use one for serial verification.</summary>
    public int MaxDegreeOfParallelism { get; init; } = DefaultParallelism;
    public int TimeoutMilliseconds { get; init; } = 5_000;
    public int MaxPaths { get; init; } = 256;
    public bool IncludeQueries { get; init; }
    public bool RequireAll { get; init; }
    public bool CheckIntermediateLanguage { get; init; }
    public NativeTarget? NativeTarget { get; init; }
    public bool NativeExecutable { get; init; }
    public string? NativeLibraryName { get; init; }
}

public sealed record VerificationDiagnostic(
    string Code,
    string Message,
    SourceLocation Location,
    string? Method = null,
    string? Hint = null,
    IReadOnlyDictionary<string, string>? Counterexample = null,
    SourceLocation? Related = null,
    ContractChange? ContractChange = null);

public sealed record ProofObligation(
    string Kind,
    string Description,
    SourceLocation Location,
    string Outcome,
    string? Query,
    string Layer = "source");

public sealed record MethodVerification(
    string Method,
    string Signature,
    SourceLocation Location,
    string ContractHash,
    ImmutableArray<string> Contracts,
    ImmutableArray<string> Dependencies,
    ImmutableArray<ProofObligation> Obligations,
    bool Verified,
    bool Reused = false,
    string? CilSha256 = null,
    string? Arm64Sha256 = null,
    string? X64Sha256 = null,
    ContractChange? ReviewedChange = null)
{
    /// <summary>Digest of the validated public checked entry point's CIL, when present.</summary>
    public string? GuardSha256 { get; init; }

    /// <summary>Calls in the reviewed implementation, including its private proof procedures.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<string>? ReviewedDependencies { get; init; }

    /// <summary>Proof procedures have no executable contract or implementation hash.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsLemma => !Contracts.IsDefault && Contracts.Contains("Lemma");
}

public sealed record VerificationResult(
    ImmutableArray<MethodVerification> Methods,
    ImmutableArray<VerificationDiagnostic> Diagnostics)
{
    public bool Success => Diagnostics.IsEmpty && Methods.Length > 0;
    public ImmutableArray<byte> VerifiedImage { get; init; } = [];
    public NativeObjectFile? NativeObject { get; init; }
}
