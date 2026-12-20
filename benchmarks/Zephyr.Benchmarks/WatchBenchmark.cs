using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Zephyr.Benchmarks;

/// <summary>From a file replacement to a complete CLI report, including verified artifact publication.</summary>
internal static class WatchBenchmark
{
    private sealed record Sample(string Target, int Checked, int Reused, double InitialMs, double MedianMs, double P95Ms);

    public static async Task RunAsync(string cli, int iterations, int jobs, IReadOnlyDictionary<string, string> sources,
        string path, string change)
    {
        if (!File.Exists(cli))
        {
            throw new FileNotFoundException("Build Zephyr.CommandLine before measuring the watcher.", cli);
        }

        DirectoryInfo temp = Directory.CreateTempSubdirectory("zephyr-watch-");
        try
        {
            string folder = temp.CreateSubdirectory("policies").FullName;
            foreach ((string name, string text) in sources)
            {
                string file = Path.Combine(folder, name);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, text);
            }

            string workingCopy = Path.Combine(folder, path);
            Sample[] samples =
            [
                await Measure("csharp", null, 1),
                await Measure("csharp+cil", "Policies.dll", 1),
                await Measure("csharp+cil+x64", "policies.o", 2)
            ];
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schema = "zephyr.watch-benchmarks/v1",
                runtime = RuntimeInformation.FrameworkDescription,
                platform = RuntimeInformation.RuntimeIdentifier,
                jobs,
                iterations,
                samples
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));

            async Task<Sample> Measure(string target, string? output, int expected)
            {
                File.WriteAllText(workingCopy, sources[path]);
                var info = new ProcessStartInfo("dotnet")
                {
                    ArgumentList = { Path.GetFullPath(cli), "watch", folder, "--all", "--json",
                        "--jobs", jobs.ToString(CultureInfo.InvariantCulture) },
                    RedirectStandardOutput = true,
                    UseShellExecute = false
                };
                if (output != null)
                {
                    output = Path.Combine(temp.FullName, output);
                    info.ArgumentList.Add("-o");
                    info.ArgumentList.Add(output);
                    if (output.EndsWith(".o", StringComparison.Ordinal))
                    {
                        info.ArgumentList.Add("--target");
                        info.ArgumentList.Add("linux-x64");
                    }
                }

                long started = Stopwatch.GetTimestamp();
                using Process process = Process.Start(info)!;
                try
                {
                    string baseline = await Receive();
                    double initial = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    int total = ReadReport(baseline, 0);
                    byte[]? previous = output == null ? null : File.ReadAllBytes(output);
                    double[] timings = new double[iterations];
                    for (int i = -2; i < iterations; i++)
                    {
                        string replacement = workingCopy + ".new";
                        File.WriteAllText(replacement, i % 2 == 0 ? change : sources[path]);
                        long begin = Stopwatch.GetTimestamp();
                        File.Move(replacement, workingCopy, overwrite: true);
                        string line = await Receive();
                        double elapsed = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
                        if (ReadReport(line, total - expected) != total)
                        {
                            throw new InvalidOperationException("Changed method count while watching.");
                        }

                        if (output != null)
                        {
                            byte[] next = File.ReadAllBytes(output);
                            if (next.Length == 0 || next.SequenceEqual(previous!))
                            {
                                throw new InvalidOperationException("The successful report did not publish the new artifact.");
                            }

                            previous = next;
                        }

                        if (i >= 0)
                        {
                            timings[i] = elapsed;
                        }
                    }

                    Array.Sort(timings);
                    return new Sample(target, expected, total - expected, initial, timings[(iterations - 1) / 2],
                        timings[(int)Math.Ceiling(0.95 * iterations) - 1]);
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                        await process.WaitForExitAsync();
                    }
                }

                async Task<string> Receive()
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                    return await process.StandardOutput.ReadLineAsync(timeout.Token) ??
                        throw new EndOfStreamException("The watch process exited without a report.");
                }

                int ReadReport(string line, int reused)
                {
                    using var json = JsonDocument.Parse(line);
                    JsonElement root = json.RootElement;
                    JsonElement stats = root.GetProperty("statistics");
                    if (!root.GetProperty("success").GetBoolean() || root.GetProperty("target").GetString() != target ||
                        stats.GetProperty("reused").GetInt32() != reused)
                    {
                        throw new InvalidOperationException(line);
                    }

                    return stats.GetProperty("methods").GetInt32();
                }
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
