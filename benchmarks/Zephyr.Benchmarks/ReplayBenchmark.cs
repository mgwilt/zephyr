using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Zephyr.Benchmarks;

internal static class ReplayBenchmark
{
    private const string Target = "linux-x64";
    private const string Policy = "examples/AgentTelemetry/Policy";

    /// <summary>Build once, then check the same object and evidence in a new process for each sample.</summary>
    public static async Task RunAsync(string cli, int iterations, int jobs)
    {
        if (!File.Exists(cli))
        {
            throw new FileNotFoundException("Build Zephyr.CommandLine before measuring replay.", cli);
        }

        DirectoryInfo temp = Directory.CreateTempSubdirectory("zephyr-replay-");
        string binary = Path.Combine(temp.FullName, "Dashboard.o");
        string evidence = Path.Combine(temp.FullName, "Dashboard.proof.json");
        try
        {
            (double buildMs, int obligations) = await MeasureAsync("native", jobs);
            int[] workers = jobs == 1 ? [1] : [1, jobs];
            double[][] samples = workers.Select(_ => new double[iterations]).ToArray();

            // Warm up both configurations once. Alternate which runs first
            // so neither consistently benefits from a more recent file read.
            for (int i = -1; i < iterations; i++)
            {
                for (int j = 0; j < workers.Length; j++)
                {
                    int index = i % 2 == 0 ? j : workers.Length - 1 - j;
                    (double elapsed, int count) = await MeasureAsync("replay", workers[index]);
                    if (count != obligations)
                    {
                        throw new InvalidOperationException("Replay changed the obligation count.");
                    }

                    if (i >= 0)
                    {
                        samples[index][i] = elapsed;
                    }
                }
            }

            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schema = "zephyr.replay-benchmarks/v1",
                runtime = RuntimeInformation.FrameworkDescription,
                platform = RuntimeInformation.RuntimeIdentifier,
                policy = Policy,
                target = Target,
                iterations,
                obligations,
                buildMs,
                evidenceBytes = new FileInfo(evidence).Length,
                samples = workers.Select((count, i) =>
                {
                    double[] timings = samples[i];
                    Array.Sort(timings);
                    return new
                    {
                        jobs = count,
                        medianMs = timings[(iterations - 1) / 2],
                        p95Ms = timings[(int)Math.Ceiling(0.95 * iterations) - 1]
                    };
                })
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        }
        finally
        {
            temp.Delete(recursive: true);
        }

        async Task<(double Elapsed, int Obligations)> MeasureAsync(string command, int workers)
        {
            var info = new ProcessStartInfo("dotnet")
            {
                ArgumentList = { Path.GetFullPath(cli), command, Policy, "--all", "--checked", "--target", Target,
                    "--lock", "examples/AgentTelemetry/contracts.lock.json", "--evidence", evidence,
                    command == "native" ? "-o" : "--binary", binary, "--format", "agent",
                    "--jobs", workers.ToString(CultureInfo.InvariantCulture) },
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            long started = Stopwatch.GetTimestamp();
            using Process process = Process.Start(info)!;
            string output;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    await process.WaitForExitAsync();
                }
            }

            double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"{command} exited with code {process.ExitCode}. {output}");
            }

            using JsonDocument report = JsonDocument.Parse(output);
            JsonElement statistics = report.RootElement.GetProperty("statistics");
            int count = statistics.GetProperty("obligations").GetInt32();
            if (!report.RootElement.GetProperty("success").GetBoolean() ||
                report.RootElement.GetProperty("target").GetString() != "csharp+cil+x64" ||
                statistics.GetProperty("methods").GetInt32() != 4 ||
                statistics.GetProperty("reused").GetInt32() != 0 || count <= 0)
            {
                throw new InvalidOperationException($"Expected fresh verification of all four dashboard methods. {output}");
            }

            return (elapsed, count);
        }
    }
}
