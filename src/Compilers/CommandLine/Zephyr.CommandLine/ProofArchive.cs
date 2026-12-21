using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Z3;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.CommandLine;

internal sealed record EvidenceFile(string Path, string Sha256)
{
    public static EvidenceFile FromFile(string path)
    {
        using FileStream file = File.OpenRead(path);
        return new EvidenceFile(System.IO.Path.GetFileName(path), Convert.ToHexStringLower(SHA256.HashData(file)));
    }
}

internal sealed record EvidenceSettings(
    string AssemblyName,
    string Language,
    string OutputKind,
    string Optimization,
    string Nullable,
    string Symbols,
    bool CheckedArithmetic,
    bool RequireAll,
    bool CheckIl,
    string? LockSha256);

// Both revisions use the same command-line settings. Record the complete
// reference inputs separately, even if all contracts and queries coincide.
internal sealed record EvidenceReview(
    string Kind,
    ImmutableArray<EvidenceFile> Sources,
    ImmutableArray<EvidenceFile> CompilerInputs,
    ImmutableArray<EvidenceFile> References)
{
    internal static bool Matches(EvidenceReview? saved, EvidenceReview? current) =>
        saved == null || current == null ? saved == current :
        saved.Kind == current.Kind &&
        !saved.Sources.IsDefaultOrEmpty && saved.Sources.SequenceEqual(current.Sources) &&
        !saved.CompilerInputs.IsDefaultOrEmpty && saved.CompilerInputs.SequenceEqual(current.CompilerInputs) &&
        !saved.References.IsDefaultOrEmpty && saved.References.SequenceEqual(current.References);
}

/// <summary>Replayable solver inputs. Evidence must match a fresh extraction before replay.</summary>
internal sealed record ProofArchive(
    string Schema,
    string Tool,
    string Solver,
    string Compiler,
    EvidenceSettings Settings,
    ImmutableArray<EvidenceFile> Toolchain,
    ImmutableArray<EvidenceFile> Sources,
    ImmutableArray<EvidenceFile> CompilerInputs,
    ImmutableArray<EvidenceFile> References,
    EvidenceFile? Binary,
    string? BindingsSha256,
    string? NativeTarget,
    Native.NativeEntryPoint? NativeEntryPoint,
    ImmutableArray<MethodVerification> Methods,
    EvidenceReview? Review = null)
{
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static ImmutableArray<EvidenceFile> CaptureToolchain()
    {
        Type[] components =
        [
            typeof(Program), typeof(ZephyrCompilation), typeof(Analyzers.EntryPointGenerator), typeof(VerifiedAttribute),
            typeof(ZephyrVerifier), typeof(Native.NativeObjectFile), typeof(ProofChecking.Certificate), typeof(CSharpCompilation),
            typeof(Microsoft.CodeAnalysis.Compilation), typeof(Context)
        ];
        string directory = Path.GetDirectoryName(typeof(Context).Assembly.Location)!;
        string library = OperatingSystem.IsWindows() ? "libz3.dll" : OperatingSystem.IsMacOS() ? "libz3.dylib" : "libz3.so";
        string native = Path.Combine(directory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", library);
        return components.Select(type => type.Assembly.Location)
            .Append(File.Exists(native) ? native : Path.Combine(directory, library))
            .Select(EvidenceFile.FromFile).OrderBy(file => file.Path, StringComparer.Ordinal).ToImmutableArray();
    }

    public static ProofArchive Create(ZephyrCompilation input, VerificationResult result, CommandOptions options,
        string? lockText, string? assemblyPath, ZephyrCompilation? baseline = null)
    {
        if (!result.Success)
        {
            throw new InvalidOperationException("Cannot issue evidence for failed verification.");
        }

        CSharpCompilation compilation = input.Compilation;
        CSharpCompilationOptions settings = compilation.Options;
        var parse = (CSharpParseOptions)compilation.SyntaxTrees.First().Options;
        var configuration = new EvidenceSettings(compilation.AssemblyName!, parse.LanguageVersion.ToString(),
            settings.OutputKind.ToString(), settings.OptimizationLevel.ToString(), settings.NullableContextOptions.ToString(),
            string.Join(";", parse.PreprocessorSymbolNames.Order(StringComparer.Ordinal)), settings.CheckOverflow,
            options.All, options.CheckIl, lockText == null ? null : Digest(Encoding.UTF8.GetBytes(lockText)));

        if ((options.ReviewKind == null) != (baseline == null))
        {
            throw new InvalidOperationException("A review archive requires both revisions.");
        }

        var review = baseline == null ? null : new EvidenceReview(options.ReviewKind!, SourceFiles(baseline),
            Trees(baseline), Dependencies(baseline));
        return new ProofArchive(review == null ? "zephyr.evidence/v2" : "zephyr.evidence/v3",
            Program.Version, Microsoft.Z3.Version.ToString(),
            typeof(CSharpCompilation).Assembly.GetName().Version!.ToString(), configuration, CaptureToolchain(),
            SourceFiles(input), Trees(input), Dependencies(input),
            assemblyPath == null ? null : new EvidenceFile(assemblyPath, Digest(result.NativeObject != null
                ? result.NativeObject.Image.ToArray()
                : result.VerifiedImage.IsDefaultOrEmpty ? File.ReadAllBytes(assemblyPath) : result.VerifiedImage.ToArray())),
            result.NativeObject?.ManagedBindings is { } bindings ? Digest(Encoding.UTF8.GetBytes(bindings)) : null,
            result.NativeObject?.Target.ToString(),
            result.NativeObject?.EntryPoint,
            result.Methods, review);

        static ImmutableArray<EvidenceFile> SourceFiles(ZephyrCompilation program) =>
            [.. program.Sources.Select(s => new EvidenceFile(s.Path, Digest(Encoding.UTF8.GetBytes(s.Text.ToString()))))];

        static ImmutableArray<EvidenceFile> Trees(ZephyrCompilation program) =>
            [.. program.Compilation.SyntaxTrees.Select(tree => new EvidenceFile(tree.FilePath,
                Digest(Encoding.UTF8.GetBytes(tree.GetText().ToString()))))];

        ImmutableArray<EvidenceFile> Dependencies(ZephyrCompilation program) =>
            LibraryBundle.ReferenceFiles(program).Concat(options.LibraryInputs.SelectMany(library => new[]
            {
                new EvidenceFile(library.Name + ".dll", library.ImageSha256),
                new EvidenceFile(library.Name + ".dll" + LibraryBundle.Extension, library.BundleSha256)
            })).ToImmutableArray();
    }

    public VerificationResult Replay(ZephyrCompilation input, VerificationResult result, CommandOptions options,
        string? lockText, CancellationToken token, ZephyrCompilation? baseline = null)
    {
        VerificationResult Reject(string reason) => result with
        {
            NativeObject = null,
            VerifiedImage = [],
            Diagnostics = [new VerificationDiagnostic("ZPH3002", reason, SourceLocation.None,
                Hint: "Rebuild the evidence from the reviewed sources and toolchain.")]
        };

        ProofArchive current = Create(input, result, options, lockText, options.Binary, baseline);
        if (baseline != null && options.Binary != null &&
            !result.VerifiedImage.AsSpan().SequenceEqual(File.ReadAllBytes(options.Binary)))
        {
            return Reject("The supplied DLL differs from the freshly checked candidate.");
        }

        if (options.Binary != null && !options.CheckIl)
        {
            using var stream = new MemoryStream();
            if (!input.Compilation.Emit(stream, cancellationToken: token).Success ||
                Digest(stream.ToArray()) != current.Binary?.Sha256)
            {
                return Reject("The assembly differs from a fresh build of these sources.");
            }
        }
        if (Schema != current.Schema || Tool != current.Tool || Solver != current.Solver || Compiler != current.Compiler ||
            Settings != current.Settings || !EvidenceReview.Matches(Review, current.Review) ||
            Toolchain.IsDefaultOrEmpty || !Toolchain.SequenceEqual(current.Toolchain) ||
            Sources.IsDefaultOrEmpty || !Sources.SequenceEqual(current.Sources) ||
            CompilerInputs.IsDefaultOrEmpty || !CompilerInputs.SequenceEqual(current.CompilerInputs) ||
            References.IsDefaultOrEmpty || !References.SequenceEqual(current.References) ||
            (Binary == null) != (current.Binary == null) || Binary?.Sha256 != current.Binary?.Sha256 ||
            NativeTarget != current.NativeTarget || NativeEntryPoint != current.NativeEntryPoint ||
            BindingsSha256 != current.BindingsSha256 || Methods.IsDefaultOrEmpty ||
            Methods.Length != current.Methods.Length)
        {
            return Reject("Evidence differs from the current program, settings, reviewed lock, artifact or toolchain.");
        }

        foreach ((MethodVerification saved, MethodVerification fresh) in Methods.Zip(current.Methods))
        {
            token.ThrowIfCancellationRequested();
            if (saved == null || !SameChange(saved.ReviewedChange, fresh.ReviewedChange) ||
                !SameDependencies(saved.ReviewedDependencies, fresh.ReviewedDependencies) || saved.Method != fresh.Method ||
                saved.ContractHash != fresh.ContractHash || !saved.Verified ||
                saved.Location != fresh.Location || saved.Reused != fresh.Reused ||
                saved.CilSha256 != fresh.CilSha256 || saved.GuardSha256 != fresh.GuardSha256 ||
                saved.Arm64Sha256 != fresh.Arm64Sha256 ||
                saved.X64Sha256 != fresh.X64Sha256 || saved.Signature != fresh.Signature ||
                saved.Contracts.IsDefault || !saved.Contracts.SequenceEqual(fresh.Contracts) ||
                saved.Dependencies.IsDefault || !saved.Dependencies.SequenceEqual(fresh.Dependencies) ||
                saved.Obligations.IsDefaultOrEmpty || saved.Obligations.Length != fresh.Obligations.Length)
            {
                return Reject($"The recorded obligations for {fresh.Method} do not match the current program.");
            }

            for (int i = 0; i < fresh.Obligations.Length; i++)
            {
                ProofObligation item = fresh.Obligations[i];
                if (item != saved.Obligations[i])
                {
                    return Reject($"Obligation {i + 1} for {fresh.Method} at line {item.Location.Line} " +
                        $"({item.Layer}, {item.Kind}) differs from the recorded evidence.");
                }
            }
        }

        // Match every query before scheduling any replay work. Only the
        // freshly extracted obligations are ever handed to the solver.
        string? error = SolverReplay.Run(current.Methods, options.Jobs, options.Timeout, token);
        return error == null ? result : Reject(error);
    }

    private static bool SameDependencies(ImmutableArray<string>? saved, ImmutableArray<string>? current) =>
        saved is { } list ? current is { } dependencies && !list.IsDefault && list.SequenceEqual(dependencies) : current == null;

    private static bool SameChange(ContractChange? saved, ContractChange? current) =>
        saved == null || current == null ? saved == current :
        saved.Kind == current.Kind && saved.ClauseOffset == current.ClauseOffset &&
        saved.ReviewedSignature == current.ReviewedSignature && saved.CandidateSignature == current.CandidateSignature &&
        saved.ReviewedHash == current.ReviewedHash && saved.CandidateHash == current.CandidateHash &&
        !saved.Removed.IsDefault && saved.Removed.SequenceEqual(current.Removed) &&
        !saved.Added.IsDefault && saved.Added.SequenceEqual(current.Added);
}
