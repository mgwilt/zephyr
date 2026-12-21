using System;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Emit;
using Zephyr.CSharp;
using Zephyr.LanguageServer;
using Zephyr.ProofChecking;
using Zephyr.Verification;

namespace Zephyr.CommandLine;

internal static class Program
{
    internal static string Version => typeof(Program).Assembly.GetName().Version!.ToString(3);

    public static async Task<int> Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, interrupt) =>
        {
            interrupt.Cancel = true;
            stop.Cancel();
        };

        if (args is ["lsp"])
        {
            try
            {
                return await ZephyrLanguageServer.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), stop.Token);
            }
            catch (OperationCanceledException)
            {
                return 130;
            }
            catch (Exception error) when (error is IOException or InvalidDataException)
            {
                Console.Error.WriteLine(error.Message);
                return 2;
            }
        }

        return await RunAsync(args, Console.Out, Console.Error, stop.Token);
    }

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellation = default)
    {
        try
        {
            CommandOptions options = CommandOptions.Parse(args);
            switch (options.Command)
            {
                case "help":
                    output.WriteLine(Help.Text);
                    return 0;
                case "version":
                    output.WriteLine(Version);
                    return 0;
                case "explain":
                    output.WriteLine(DiagnosticHelp.Explain(options.Inputs[0]));
                    return 0;
                case "lower":
                    if (options.BuildRequest != null)
                    {
                        ValidatePaths(options, new Inputs(options));
                    }

                    Lower(options, output);
                    return 0;
            }

            var inputs = new Inputs(options);
            ValidatePaths(options, inputs);
            if (options.ReviewKind != null)
            {
                var before = new Inputs(options.ForInput(options.Inputs[0]));
                var after = new Inputs(options.ForInput(options.Inputs[1]));
                ZephyrCompilation baseline = before.Load();
                ZephyrCompilation candidate = after.Load();
                if (!before.LibraryInputs.SequenceEqual(after.LibraryInputs))
                {
                    throw new ArgumentException("A referenced library changed during comparison.");
                }

                return Check(options.WithLibraries(after.LibraryInputs), candidate, null, output, cancellation, ReadLock(options), baseline);
            }

            if (options.Command == "watch")
            {
                return await WatchAsync(options, inputs, output, cancellation);
            }

            ZephyrCompilation current = inputs.Load();
            return Check(options.WithLibraries(inputs.LibraryInputs), current, null, output, cancellation, ReadLock(options));
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or
            JsonException or BadImageFormatException or DllNotFoundException or Microsoft.Z3.Z3Exception)
        {
            error.WriteLine($"zephyr: {exception.Message}");
            return 2;
        }
    }

    private sealed record Review(string Text, ContractLock Contract);
    private const int Superseded = -1;

    private static Review? ReadLock(CommandOptions options, Review? previous = null)
    {
        if (options.Lock == null)
        {
            return null;
        }

        string text = File.ReadAllText(options.Lock);
        if (text == previous?.Text)
        {
            return previous;
        }

        ContractLock contract = Output.Parse<ContractLock>(text);
        contract.Validate();
        return new Review(text, contract);
    }

    private static async Task<int> WatchAsync(CommandOptions options, Inputs inputs, TextWriter output, CancellationToken token)
    {
        using var changes = new WatchChanges(options, inputs);
        var session = new VerificationSession();
        ZephyrCompilation? previous = null;
        Review? previousReview = null;
        VerificationDiagnostic? failure = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            ZephyrCompilation? input = null;
            Review? review = null;
            try
            {
                input = inputs.Load(previous);
                review = ReadLock(options, previousReview);
            }
            catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or JsonException)
            {
                // Editors can replace inputs with a rename or a partial write.
                // Supersede the old report immediately and retry both inputs.
                string code = exception is Inputs.LibraryInputException ? "ZPH1013" : input == null ? "ZPH1000" : "ZPH3001";
                var diagnostic = new VerificationDiagnostic(code, exception.Message, SourceLocation.None,
                    Hint: "Watching for the source, referenced libraries and reviewed lock to become available.");
                if (diagnostic != failure)
                {
                    Output.Print(output, options, new VerificationResult([], [diagnostic]), null);
                    failure = diagnostic;
                }

                await changes.WaitAsync(token);
                continue;
            }

            if (failure != null || !ReferenceEquals(input, previous) || !ReferenceEquals(review, previousReview))
            {
                if (Check(options.WithLibraries(inputs.LibraryInputs), input, session, output, token, review,
                    isCurrent: IsCurrent) == Superseded)
                {
                    continue;
                }

                previous = input;
                previousReview = review;
                failure = null;
            }

            await changes.WaitAsync(token);

            bool IsCurrent()
            {
                try
                {
                    long start = Stopwatch.GetTimestamp();
                    bool current = ReferenceEquals(input, inputs.Load(input)) &&
                        ReferenceEquals(review, ReadLock(options, review));
                    changes.AfterEdit(Stopwatch.GetElapsedTime(start));
                    return current;
                }
                catch (Exception exception) when (exception is ArgumentException or IOException or
                    UnauthorizedAccessException or JsonException)
                {
                    // The next iteration reports any persistent input failure.
                    return false;
                }
            }
        }
    }

    private static int Check(CommandOptions options, ZephyrCompilation input, VerificationSession? session,
        TextWriter writer, CancellationToken cancellation, Review? review, ZephyrCompilation? baseline = null,
        Func<bool>? isCurrent = null)
    {
        var settings = new VerificationOptions
        {
            RequireAll = options.All,
            NativeTarget = options.Target,
            NativeExecutable = options.NativeExecutable,
            NativeLibraryName = options.Bindings == null ? null :
                Path.GetFileNameWithoutExtension(options.Output ?? options.Binary!),
            CheckIntermediateLanguage = options.CheckIl,
            MaxPaths = options.MaxPaths,
            MaxDegreeOfParallelism = options.Jobs,
            TimeoutMilliseconds = options.Timeout,
            IncludeQueries = options.Evidence != null
        };
        var verifier = new ZephyrVerifier();
        VerificationResult result = options.ReviewKind == "refine"
            ? verifier.Refine(baseline!, input, settings, review?.Contract, cancellation)
            : baseline != null ? verifier.Compare(baseline, input, settings, cancellation)
            : options.Binary != null && options.CheckIl && options.Target == null
                ? verifier.VerifyImage(input, ImmutableArray.Create(File.ReadAllBytes(options.Binary)), settings, cancellation)
            : session?.Verify(input, settings, review?.Contract, cancellation) ?? verifier.Verify(input, settings, cancellation);
        if (review != null && options.ReviewKind != "refine" && session == null)
        {
            result = review.Contract.Enforce(result);
        }

        if (options.Binary != null && result.NativeObject is { } native &&
            !native.Image.AsSpan().SequenceEqual(File.ReadAllBytes(options.Binary)))
        {
            result = result with
            {
                VerifiedImage = [],
                NativeObject = null,
                Diagnostics = [new VerificationDiagnostic("ZPH5003", "The native file differs from the validated output.",
                    SourceLocation.None, Hint: "Check the object format, source revision and target.")]
            };
        }

        string? artifact = null;
        if (options.Binary != null && options.Bindings != null && result.NativeObject?.ManagedBindings is { } generated &&
            !File.ReadAllBytes(options.Bindings).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(generated)))
        {
            result = result with
            {
                VerifiedImage = [],
                NativeObject = null,
                Diagnostics = [new VerificationDiagnostic("ZPH5005", "The managed bindings differ from the generated code.",
                    SourceLocation.None, Hint: DiagnosticHelp.Explain("ZPH5005"))]
            };
        }

        // Complete certificate checking before publishing any artifacts.
        // An uncertifiable obligation must fail the entire requested build.
        byte[]? evidence = null;
        byte[]? certificate = null;
        ProofArchive? replay = null;
        if (result.Success && options.Certificate != null)
        {
            try
            {
                if (options.Command == "replay")
                {
                    evidence = EvidenceQueries.ReadFile(options.Evidence!);
                    Certificate.Parse(EvidenceQueries.ReadFile(options.Certificate), cancellation)
                        .Check(EvidenceQueries.Parse(evidence), cancellation);
                    replay = Output.Parse<ProofArchive>(Encoding.UTF8.GetString(evidence));
                }
                else
                {
                    ProofArchive archive = ProofArchive.Create(input, result, options, review?.Text,
                        options.WritesAssembly || options.WritesNative ? options.Output : options.Binary, baseline);
                    evidence = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(archive, Output.Json) + "\n");
                    certificate = CertificateWriter.Create(evidence, options.Timeout, cancellation);
                }
            }
            catch (Exception exception) when (exception is CertificateException or JsonException)
            {
                result = result with
                {
                    VerifiedImage = [],
                    NativeObject = null,
                    Diagnostics = [new VerificationDiagnostic("ZPH3008", exception.Message, SourceLocation.None,
                        Hint: DiagnosticHelp.Explain("ZPH3008"))]
                };
            }
        }

        // A long proof may finish after a newer edit. Discard the obsolete
        // snapshot before replacing the last successful build or its report.
        cancellation.ThrowIfCancellationRequested();
        if (isCurrent != null && !isCurrent())
        {
            return Superseded;
        }

        if (result.Success)
        {
            switch (options.Command)
            {
                case "lock":
                    Output.WriteJson(options.Output!, ContractLock.Create(result), options.Force);
                    artifact = options.Output;
                    break;
                case "build":
                case "watch" or "compare" or "refine" when options.WritesAssembly:
                    result = Build(input, result, options, cancellation);
                    artifact = result.Success ? options.Output : null;
                    break;
                case "native":
                case "watch" when options.WritesNative:
                    artifact = options.Output!;
                    if (options.NativeExecutable)
                    {
                        Output.Write(artifact, result.NativeObject!.Image.ToArray(), executable: true);
                        break;
                    }

                    if (options.Bindings != null)
                    {
                        Output.Write(options.Bindings, result.NativeObject!.ManagedBindings!);
                    }

                    Output.Write(Path.ChangeExtension(artifact, ".h"), result.NativeObject!.Header);
                    Output.Write(artifact, result.NativeObject.Image.ToArray());
                    break;
                case "replay":
                    result = (replay ?? Output.Load<ProofArchive>(options.Evidence!))
                        .Replay(input, result, options, review?.Text, cancellation, baseline);
                    break;
            }

            if (result.Success && options.ExportPath is { } export)
            {
                Output.WriteJson(export, LibraryBundle.Create(input, result.VerifiedImage, options.LibraryInputs));
            }

            if (result.Success && certificate != null)
            {
                Output.Write(options.Evidence!, evidence!);
                Output.Write(options.Certificate!, certificate);
            }
            else if (result.Success && options.Evidence != null && options.Command != "replay")
            {
                ProofArchive archive = ProofArchive.Create(input, result, options, review?.Text,
                    options.WritesAssembly || options.WritesNative ? artifact : options.Binary, baseline);
                Output.WriteJson(options.Evidence, archive);
            }
        }

        Output.Print(writer, options, result, artifact);
        return result.Success ? 0 : 1;
    }

    private static VerificationResult Build(ZephyrCompilation input, VerificationResult result,
        CommandOptions options, CancellationToken cancellation)
    {
        using var buffer = new MemoryStream();
        if (result.VerifiedImage.IsDefaultOrEmpty)
        {
            EmitResult emit = input.Compilation.Emit(buffer, cancellationToken: cancellation);
            if (!emit.Success)
            {
                return result with
                {
                    Diagnostics = [.. emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                        .Select(d => new VerificationDiagnostic(d.Id, d.GetMessage(), input.Map(d.Location)))]
                };
            }
        }

        string path = options.Output!;
        string contracts = typeof(VerifiedAttribute).Assembly.Location;
        string dependency = DependencyPath(path);
        if (!Inputs.OutputComparer.Equals(contracts, dependency))
        {
            Output.Write(dependency, File.ReadAllBytes(contracts));
        }

        if (options.Executable)
        {
            Output.WriteJson(Path.ChangeExtension(path, ".runtimeconfig.json"), new
            {
                runtimeOptions = new { tfm = "net10.0", framework = new { name = "Microsoft.NETCore.App", version = "10.0.0" } }
            });
        }

        var image = result.VerifiedImage.IsDefaultOrEmpty ? buffer.ToArray() : result.VerifiedImage.ToArray();
        Output.Write(path, image);
        return result with { VerifiedImage = ImmutableArray.Create(image) };
    }

    private static string DependencyPath(string path) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetFileName(typeof(VerifiedAttribute).Assembly.Location));

    private static void ValidatePaths(CommandOptions options, Inputs inputs)
    {
        if (options.WritesAssembly && !options.Output!.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Build output must be a .dll file.");
        }

        if (options.WritesNative && options.NativeExecutable &&
            !options.Output!.EndsWith(".elf", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Use a .elf file for a standalone Linux executable.");
        }

        if (options.WritesNative && !options.NativeExecutable && !options.Output!.EndsWith(".o", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Native output must be a .o file. A matching .h file is generated alongside it.");
        }

        if (options.WritesNative && options.Bindings is { } bindings && File.Exists(bindings) &&
            !File.ReadAllText(bindings).StartsWith("// <auto-generated/>\n// Zephyr managed bindings.", StringComparison.Ordinal))
        {
            throw new ArgumentException("Refusing to overwrite a C# file that was not generated as Zephyr managed bindings.");
        }

        string?[] files = [options.Report, options.Evidence, options.Output, options.Lock, options.Binary, options.BuildRequest,
            options.ExportPath, options.Certificate,
            options.WritesAssembly ? DependencyPath(options.Output!) : null,
            options.WritesNative && !options.NativeExecutable ? Path.ChangeExtension(options.Output, ".h") : null,
            options.WritesAssembly && options.Executable ? Path.ChangeExtension(options.Output, ".runtimeconfig.json") : null];
        string[] paths = files.OfType<string>().Select(Path.GetFullPath).ToArray();
        if (paths.Distinct(Inputs.OutputComparer).Count() != paths.Length ||
            paths.Intersect(inputs.ExternalFiles.Select(Path.GetFullPath), Inputs.OutputComparer).Any() ||
            paths.Any(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                              path.EndsWith(".zcs", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("Specify distinct artifact paths separate from source files.");
        }
    }

    private static void Lower(CommandOptions options, TextWriter output)
    {
        if (options.BuildRequest != null && options.Output is { } listPath)
        {
            // Stage dialect sources separately. The SDK compiles exactly the files on
            // this list, so renamed or deleted inputs cannot leave stale compilation units.
            string directory = Path.GetDirectoryName(Path.GetFullPath(listPath))!;
            var files = new StringBuilder();
            foreach (SourceDocument document in new Inputs(options).Load().Sources.Where(s =>
                s.Path.EndsWith(".zcs", StringComparison.OrdinalIgnoreCase)))
            {
                string id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(document.Path)))[..16];
                string target = Path.Combine(directory, $"{id}.g.cs");
                string content = "#nullable enable\n#line 1 \"" + document.Path + "\"\n" + document.Tree.GetText();
                if (!File.Exists(target) || File.ReadAllText(target) != content)
                {
                    Output.Write(target, content);
                }

                files.AppendLine(target);
            }

            Output.Write(listPath, files.ToString());
            return;
        }

        string path = options.Inputs.Single();
        if (!path.EndsWith(".zcs", StringComparison.OrdinalIgnoreCase) || options.Output is { } destination &&
            !destination.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Lower expects a .zcs input and optional .cs output.");
        }

        var source = SourceDocument.Parse(path, File.ReadAllText(path),
            new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp14,
                preprocessorSymbols: options.Defines));
        string lowered = ZephyrCompilation.Create([source]).Resolve(source).Tree.GetText().ToString();
        if (options.Output == null)
        {
            output.Write(lowered);
        }
        else
        {
            Output.Write(options.Output, lowered);
        }
    }
}
