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
    ImmutableArray<MethodVerification> Methods)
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
        string? lockText, string? assemblyPath)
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

        return new ProofArchive("zephyr.evidence/v2", Program.Version, Microsoft.Z3.Version.ToString(),
            typeof(CSharpCompilation).Assembly.GetName().Version!.ToString(), configuration, CaptureToolchain(),
            input.Sources.Select(s => new EvidenceFile(s.Path, Digest(Encoding.UTF8.GetBytes(s.Text.ToString())))).ToImmutableArray(),
            compilation.SyntaxTrees.Select(tree => new EvidenceFile(tree.FilePath,
                Digest(Encoding.UTF8.GetBytes(tree.GetText().ToString())))).ToImmutableArray(),
            LibraryBundle.ReferenceFiles(input).Concat(options.LibraryInputs.SelectMany(library => new[]
            {
                new EvidenceFile(library.Name + ".dll", library.ImageSha256),
                new EvidenceFile(library.Name + ".dll" + LibraryBundle.Extension, library.BundleSha256)
            })).ToImmutableArray(),
            assemblyPath == null ? null : new EvidenceFile(assemblyPath, Digest(result.NativeObject != null
                ? result.NativeObject.Image.ToArray()
                : result.VerifiedImage.IsDefaultOrEmpty ? File.ReadAllBytes(assemblyPath) : result.VerifiedImage.ToArray())),
            result.NativeObject?.ManagedBindings is { } bindings ? Digest(Encoding.UTF8.GetBytes(bindings)) : null,
            result.NativeObject?.Target.ToString(),
            result.NativeObject?.EntryPoint,
            result.Methods);
    }

    public VerificationResult Replay(ZephyrCompilation input, VerificationResult result, CommandOptions options,
        string? lockText, CancellationToken token)
    {
        VerificationResult Reject(string reason) => result with
        {
            NativeObject = null,
            VerifiedImage = [],
            Diagnostics = [new VerificationDiagnostic("ZPH3002", reason, SourceLocation.None,
                Hint: "Rebuild the evidence from the reviewed sources and toolchain.")]
        };

        ProofArchive current = Create(input, result, options, lockText, options.Binary);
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
            Settings != current.Settings || Toolchain.IsDefaultOrEmpty || !Toolchain.SequenceEqual(current.Toolchain) ||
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
            if (saved == null || saved.ReviewedChange != null || saved.Method != fresh.Method ||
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

            for (int i = 0; i < fresh.Obligations.Length; i++)
            {
                ProofObligation obligation = fresh.Obligations[i];
                token.ThrowIfCancellationRequested();
                // A solver per query still shares AST identifiers when
                // contexts are reused. Those identifiers affect rewriting
                // and search order. Replay each obligation in isolation so
                // adding an unrelated method cannot perturb later queries.
                using var context = new Context();
                using CancellationTokenRegistration registration = token.Register(context.Interrupt);
                using Params parameters = context.MkParams();
                parameters.Add("timeout", (uint)options.Timeout);
                using Solver solver = context.MkSolver();
                solver.Parameters = parameters;
                foreach (BoolExpr assertion in context.ParseSMTLIB2String(obligation.Query!))
                {
                    solver.Assert((BoolExpr)assertion.Simplify());
                }
                Status expected = obligation.Kind == "domain" ? Status.SATISFIABLE : Status.UNSATISFIABLE;
                Status actual = solver.Check();
                if (actual != expected)
                {
                    string reason = actual == Status.UNKNOWN ? solver.ReasonUnknown : actual.ToString();
                    return Reject($"Fresh solver replay failed for obligation {i + 1} of {fresh.Method} at line " +
                        $"{obligation.Location.Line} ({obligation.Layer}, {obligation.Kind}, {reason}). {obligation.Description}");
                }
            }
        }

        return result;
    }
}
