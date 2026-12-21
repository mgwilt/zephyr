using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Tools;
using Zephyr.Verification;

namespace Zephyr.CommandLine;

internal static class Output
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static readonly JsonSerializerOptions CompactJson = new(Json) { WriteIndented = false };

    public static void Write(string path, string text, bool overwrite = true) =>
        Write(path, Encoding.UTF8.GetBytes(text), overwrite);

    public static void Write(string path, byte[] data, bool overwrite = true, bool executable = false)
    {
        string target = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, data);
            if (executable && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temporary, File.GetUnixFileMode(temporary) | UnixFileMode.UserExecute);
            }

            File.Move(temporary, target, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static void WriteJson<T>(string path, T value, bool overwrite = true) =>
        Write(path, JsonSerializer.Serialize(value, Json) + "\n", overwrite);

    public static T Load<T>(string path) => Parse<T>(File.ReadAllText(path));

    public static T Parse<T>(string text) =>
        JsonSerializer.Deserialize<T>(text, Json) ?? throw new ArgumentException("Invalid JSON document.");

    public static void Print(TextWriter writer, CommandOptions options, VerificationResult result, string? artifact)
    {
        var statistics = AgentReport.Counts.From(result);
        var report = new
        {
            schema = "zephyr.verification/v1",
            success = result.Success,
            status = result.Success ? "verified" : "failed",
            target = options.Target is { } platform ? NativeTargets.VerificationLayers(platform) :
                options.ReviewKind == "refine" ? (options.CheckIl ? "refinement+cil" : "refinement") :
                options.ReviewKind == "compare" ? "equivalence" : options.CheckIl ? "csharp+cil" : "csharp",
            nativeTarget = options.Target?.ToString(),
            nativeObjectSha256 = options.NativeExecutable ? null : result.NativeObject?.Sha256,
            nativeExecutableSha256 = options.NativeExecutable ? result.NativeObject?.Sha256 : null,
            nativeEntryPoint = result.NativeObject?.EntryPoint,
            nativeSymbols = result.NativeObject?.Symbols,
            bindings = result.NativeObject?.ManagedBindings == null ? null : options.Bindings,
            statistics,
            artifact,
            certificate = result.Success ? options.Certificate : null,
            export = result.Success ? options.ExportPath : null,
            libraries = options.LibraryInputs.IsEmpty ? null : options.LibraryInputs.ToArray(),
            result.Diagnostics,
            result.Methods
        };
        if (options.Report != null)
        {
            WriteJson(options.Report, report);
        }

        if (options.Format != "text")
        {
            object document = options.Format switch
            {
                "sarif" => Sarif(result),
                "agent" => AgentReport.Create(result, report.target, options.Target, files: new
                {
                    options.Report,
                    options.Binary,
                    options.Lock,
                    report.artifact,
                    report.bindings,
                    report.certificate,
                    report.export,
                    report.libraries,
                    evidence = result.Success ? options.Evidence : null
                }),
                _ => report
            };
            bool compact = options.Command == "watch" || options.Format == "agent";
            writer.WriteLine(JsonSerializer.Serialize(document, compact ? CompactJson : Json));
            return;
        }

        foreach (VerificationDiagnostic error in result.Diagnostics)
        {
            string position = error.Location.Line == 0 ? "zephyr" : Position(error.Location);
            writer.WriteLine($"{position}: error {error.Code}: {error.Message}");
            if (error.Method != null)
            {
                writer.WriteLine($"  in {error.Method}");
            }

            if (error.Related != null)
            {
                writer.WriteLine($"  contract at {Position(error.Related)}");
            }

            if (error.Counterexample is { Count: > 0 })
            {
                writer.WriteLine("  witness  " + string.Join(", ", error.Counterexample.Select(p => $"{p.Key} = {p.Value}")));
            }

            if (error.ContractChange is { } change)
            {
                WriteChange(writer, change);
            }

            if (error.Hint != null)
            {
                writer.WriteLine($"  {error.Hint}");
            }
        }

        if (options.Verbose)
        {
            foreach (MethodVerification method in result.Methods)
            {
                string outcome = method.Reused ? "cached" : method.Verified ? "checked" : "failed";
                if (method.IsLemma)
                {
                    outcome += " lemma";
                }

                writer.WriteLine($"  {outcome}  {method.Method}  ({method.Obligations.Length} obligations)");
                if (method is { Verified: true, ReviewedChange: { } change })
                {
                    WriteChange(writer, change);
                }
            }
        }

        string target = options.Target != null ? $"C#, CIL and {options.Target}" :
            options.ReviewKind == "refine" ? (options.CheckIl ? "contract refinement and CIL" : "contract refinement") :
            options.ReviewKind == "compare" ? "C# and CIL equivalence" : options.CheckIl ? "C# and CIL" : "C#";
        string proofs = statistics.Lemmas == 0 ? "" : $", {statistics.Lemmas} lemma(s)";
        writer.WriteLine(result.Success
            ? $"Verified {statistics.Methods - statistics.Lemmas} method(s){proofs}, {statistics.Obligations} obligation(s) ({target})."
            : $"Verification failed with {result.Diagnostics.Length} error(s).");
        if (artifact != null)
        {
            writer.WriteLine($"Wrote {artifact}");
        }

        if (result.Success && options.Certificate != null)
        {
            writer.WriteLine($"Checked certificate {options.Certificate}");
        }
    }

    private static string Position(SourceLocation where) => $"{where.Path}({where.Line},{where.Column})";

    private static void WriteChange(TextWriter writer, ContractChange change)
    {
        if (change.Kind == "binding")
        {
            writer.WriteLine($"  - {change.ReviewedHash}");
            writer.WriteLine($"  + {change.CandidateHash}");
            return;
        }

        if (change.ReviewedSignature != change.CandidateSignature)
        {
            if (change.ReviewedSignature != null)
            {
                writer.WriteLine($"  - {change.ReviewedSignature}");
            }

            if (change.CandidateSignature != null)
            {
                writer.WriteLine($"  + {change.CandidateSignature}");
            }
        }

        foreach (string clause in change.Removed)
        {
            writer.WriteLine($"  - {clause}");
        }

        foreach (string clause in change.Added)
        {
            writer.WriteLine($"  + {clause}");
        }
    }

    private static object Sarif(VerificationResult result)
    {
        static object[] Locations(SourceLocation where) => where.Line == 0 ? [] :
        [
            new
            {
                physicalLocation = new
                {
                    artifactLocation = new { uri = UriFor(where.Path) },
                    region = new { startLine = where.Line, startColumn = where.Column, where.EndLine, where.EndColumn }
                }
            }
        ];

        return new
        {
            version = "2.1.0",
            runs = new[]
            {
                new
                {
                    tool = new { driver = new { name = "Zephyr", version = Program.Version } },
                    results = result.Diagnostics.Select(error => new
                    {
                        ruleId = error.Code,
                        level = "error",
                        message = new { text = error.Message },
                        locations = Locations(error.Location),
                        properties = new { error.Method, error.Hint, error.Counterexample, error.Related, error.ContractChange }
                    })
                }
            }
        };
    }

    private static string UriFor(string path) => Path.IsPathRooted(path) ? new Uri(path).AbsoluteUri :
        string.Join('/', path.Replace('\\', '/').Split('/').Select(Uri.EscapeDataString));
}
