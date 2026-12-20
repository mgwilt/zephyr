using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Benchmarks;

/// <summary>Measures changes to real policies in the same process as the editor proof session.</summary>
internal static class Program
{
    private const string Budget = "AgentPolicies/ContextBudget.zcs";
    private const string Grant = "AgentWorkflow/Baseline.zcs";

    private sealed record Sample(string Scenario, int Checked, int Reused, double MedianMs, double P95Ms,
        long MedianManagedBytes);

    public static async Task<int> Main(string[] args)
    {
        int iterations = 20;
        int jobs = VerificationOptions.DefaultParallelism;
        if (args is [_, "--jobs", var requested, ..] &&
            int.TryParse(requested, NumberStyles.None, CultureInfo.InvariantCulture, out jobs) && jobs > 0)
        {
            args = [args[0], .. args[3..]];
        }

        if (args.Length > 1 && args is not [_, "--watch" or "--replay", _] || args.Length >= 1 &&
            (!int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out iterations) || iterations < 1))
        {
            Console.Error.WriteLine("Run Zephyr.Benchmarks [iterations [--jobs COUNT] [--watch PATH/zephyr.dll | --replay PATH/zephyr.dll]] from the repository root.");
            return 2;
        }

        if (args is [_, "--replay", var compiler])
        {
            await ReplayBenchmark.RunAsync(compiler, iterations, jobs);
            return 0;
        }

        var files = new[] { "AgentPolicies", "AgentRules" }
            .SelectMany(folder => Directory.EnumerateFiles("examples/" + folder, "*.*cs"))
            .Select(path => path.Replace('\\', '/')[9..])
            .Append(Grant)
            .Order(StringComparer.Ordinal)
            .ToDictionary(path => path, Read, StringComparer.Ordinal);
        string body = Change("checked(window - prompt - outputReserve)", "checked(window - outputReserve - prompt)");
        if (args.Length == 3)
        {
            await WatchBenchmark.RunAsync(args[2], iterations, jobs, files, Budget, body);
            return 0;
        }

        string requirement = Change("requires window > 0;", "requires window >= 1;");
        string regression = Read("AgentWorkflow/Regression.zcs");
        var verifier = new ZephyrVerifier();
        var session = new VerificationSession();
        var options = new VerificationOptions { RequireAll = true, MaxDegreeOfParallelism = jobs };
        long first = Stopwatch.GetTimestamp();
        ZephyrCompilation input = Compile();
        VerificationResult baseline = session.Verify(input, options);
        double initialMs = Stopwatch.GetElapsedTime(first).TotalMilliseconds;
        int total = baseline.Methods.Length;
        Validate(baseline, total);
        var samples = new List<Sample>();
        MeasureEdits("");
        options = options with { CheckIntermediateLanguage = true };
        input = Compile();
        session = new VerificationSession();
        VerificationResult managed = session.Verify(input, options);
        Validate(managed, total);
        MeasureEdits("managed-");
        options = options with { NativeTarget = NativeTarget.LinuxX64 };
        input = Compile();
        session = new VerificationSession();
        VerificationResult native = session.Verify(input, options);
        Validate(native, total);
        MeasureEdits("native-");

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            schema = "zephyr.benchmarks/v1",
            runtime = RuntimeInformation.FrameworkDescription,
            platform = RuntimeInformation.RuntimeIdentifier,
            jobs,
            methods = total,
            obligations = baseline.Methods.Sum(m => m.Obligations.Length),
            managedObligations = managed.Methods.Sum(m => m.Obligations.Length),
            nativeTarget = native.NativeObject!.Target.ToString(),
            nativeObligations = native.Methods.Sum(m => m.Obligations.Length),
            iterations,
            initialMs,
            samples
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return 0;

        static string Read(string path) => File.ReadAllText("examples/" + path);

        string Change(string original, string replacement)
        {
            if (!files[Budget].Contains(original, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Update the benchmark edit for {Budget}.");
            }

            return files[Budget].Replace(original, replacement, StringComparison.Ordinal);
        }

        ZephyrCompilation Compile() => ZephyrCompilation.Create(files.Select(f => SourceDocument.Parse(f.Key, f.Value)));

        void MeasureEdits(string prefix)
        {
            samples.Add(Measure(prefix + "fresh", _ => verifier.Verify(Compile(), options), total));
            samples.Add(Measure(prefix + "unchanged", _ => session.Verify(input, options), 0, batchSize: 10000));
            // A native body edit must also invalidate the caller that inlines this method.
            samples.Add(Measure(prefix + "body", i => Edit(Budget, i % 2 == 0 ? body : files[Budget]),
                options.NativeTarget == null ? 1 : 2));
            samples.Add(Measure(prefix + "contract", i => Edit(Budget, i % 2 == 0 ? requirement : files[Budget]), 2));
            samples.Add(Measure(prefix + "regression", _ => Edit(Grant, regression), 1, expectFailure: true));
        }

        VerificationResult Edit(string path, string text)
        {
            var updated = input.Replace(input.Sources.Single(doc => doc.Path == path), SourceDocument.Parse(path, text));
            VerificationResult result = session.Verify(updated, options);
            if (result.Success)
            {
                input = updated;
            }

            return result;
        }

        void Validate(VerificationResult result, int expected, bool expectFailure = false)
        {
            if (result.Success == expectFailure || result.Methods.Length != total ||
                result.Success && options.NativeTarget != null && result.NativeObject?.Symbols.Length != total ||
                result.Methods.Count(m => !m.Reused) != expected ||
                expectFailure && result.Diagnostics is not [{ Code: "ZPH2001", Counterexample: not null }])
            {
                throw new InvalidOperationException($"Expected {expected} fresh proofs. " +
                    string.Join(", ", result.Methods.Where(m => !m.Reused).Select(m => m.Method)) +
                    Environment.NewLine + string.Join(Environment.NewLine, result.Diagnostics));
            }
        }

        Sample Measure(string name, Func<int, VerificationResult> run, int expected, bool expectFailure = false,
            int batchSize = 1)
        {
            // Warm up in pairs. Each scenario starts and ends at the baseline.
            Validate(run(0), expected, expectFailure);
            Validate(run(1), expected, expectFailure);
            double[] elapsed = new double[iterations];
            long[] allocated = new long[iterations];
            for (int i = 0; i < iterations; i++)
            {
                long startBytes = GC.GetTotalAllocatedBytes(precise: true);
                long start = Stopwatch.GetTimestamp();
                VerificationResult result = run(i);
                for (int j = 1; j < batchSize; j++)
                {
                    result = run(i);
                }

                elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds / batchSize;
                allocated[i] = (GC.GetTotalAllocatedBytes(precise: true) - startBytes) / batchSize;
                Validate(result, expected, expectFailure);
            }

            if (iterations % 2 != 0)
            {
                Validate(run(1), expected, expectFailure);
            }

            Array.Sort(elapsed);
            Array.Sort(allocated);
            int middle = (iterations - 1) / 2;
            return new Sample(name, expected, total - expected, elapsed[middle],
                elapsed[(int)Math.Ceiling(0.95 * iterations) - 1], allocated[middle]);
        }
    }
}
