using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Zephyr.CommandLine;

namespace Zephyr.IntegrationTests;

public abstract class CliFixture : IDisposable
{
    protected sealed record Execution(int ExitCode, string Output, string Error)
    {
        public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Output);
    }

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("zephyr integration ");
    protected static string Root { get; } = FindRoot();
    protected string FilePath(string name) => Path.Combine(_directory.FullName, name);
    protected static string Example(string name) => Path.Combine(Root, "examples", name);

    // Opt in only for expensive proofs. Leave the CLI defaults under test elsewhere.
    protected static string[] ProofTimeout => Environment.GetEnvironmentVariable("ZephyrTimeout") is { Length: > 0 } value
        ? ["--timeout", value]
        : [];

    private static string FindRoot()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Zephyr.slnx")))
        {
            root = root.Parent;
        }

        return root?.FullName ?? throw new InvalidOperationException("Cannot locate the repository.");
    }

    protected static async Task<Execution> Run(int expected, params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = await Program.RunAsync(args, stdout, stderr);
        var result = new Execution(exit, stdout.ToString(), stderr.ToString());
        Assert.True(expected == exit, $"Expected exit {expected}, got {exit}.\n{result.Error}\n{result.Output}");
        return result;
    }

    protected static JsonElement Standalone(int exit, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        int actual = ProofChecker.Program.Run([.. args, "--json"], output, error);
        Assert.True(actual == exit, $"Expected {exit}, got {actual}. {output} {error}");
        JsonElement report = JsonSerializer.Deserialize<JsonElement>(output.ToString());
        Assert.Equal(exit == 0, report.GetProperty("success").GetBoolean());
        return report;
    }

    public void Dispose()
    {
        _directory.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }
}
