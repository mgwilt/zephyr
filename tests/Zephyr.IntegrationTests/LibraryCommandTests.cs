using System;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Zephyr.IntegrationTests;

public sealed class LibraryCommandTests : CliFixture
{
    private static string Policy => Example("AgentLibraries/Policy/ToolBudget.zcs");
    private static string Runner => Example("AgentLibraries/Runner/Reservations.zcs");
    private string Library => FilePath("AgentPolicy.dll");
    private string Companion => Library + ".zephyr.json";

    private async Task Export()
    {
        Execution result = await Run(0, "build", Policy, "-o", Library, "--json", "--export", "--checked", "--define", "TOOLS");
        Assert.Equal(Companion, result.Json.GetProperty("export").GetString());
        Assert.True(File.Exists(Companion));
    }

    [Fact]
    public async Task CapturesTheWholeGraphInLocksReportsAndReplay()
    {
        await Export();
        string contract = FilePath("review.json");
        string proof = FilePath("evidence.json");
        string output = FilePath("Runner.dll");
        await Run(0, "lock", Runner, "--library", Library, "-o", contract);
        Assert.Contains("[AgentPolicy]AgentPolicy.ToolBudget", File.ReadAllText(contract));
        Execution result = await Run(0, "build", Runner, "-o", output, "--library", Library,
            "--lock", contract, "--evidence", proof, "--json");
        Assert.Equal(5, result.Json.GetProperty("methods").GetArrayLength());
        Assert.Contains("RequiresRefinement(remaining, global::AgentPolicy.ToolBudget.Balance(remaining))", File.ReadAllText(contract));
        Assert.Equal("AgentPolicy", result.Json.GetProperty("libraries")[0].GetProperty("name").GetString());
        Assert.Equal("csharp+cil", result.Json.GetProperty("target").GetString());
        string[] replay = ["replay", Runner, "--library", Library, "--lock", contract, "--binary", output, "--evidence", proof];
        await Run(0, replay);
        File.AppendAllText(Companion, "\n");
        Assert.Contains("ZPH3002", (await Run(1, replay)).Output);
    }

    [Fact]
    public async Task RevalidatesTransitiveReferencesAndPinsTheExactProducer()
    {
        await Export();
        string middle = FilePath("Middle.dll");
        string end = FilePath("End.zcs");
        File.WriteAllText(end, """
            public static class Host
            {
                public static verified int Preview(int n)
                    requires n >= 0;
                    ensures result == n;
                    => AgentRunner.Reservations.Reserve(false, n, 500);
            }
            """);
        await Run(0, "build", Runner, "--library", Library, "-o", middle, "--export");
        await Run(0, "verify", end, "--library", Library, "--library", middle);
        await Run(0, "verify", end, "--library", middle, "--library", Library);
        Assert.Contains("Missing or changed dependency", (await Run(2, "verify", end, "--library", middle)).Error);
        File.AppendAllText(Companion, " ");
        Assert.Contains("Missing or changed dependency",
            (await Run(2, "verify", end, "--library", middle, "--library", Library)).Error);
    }

    [Fact]
    public async Task ReconstructsSourcesWithoutReadingThePathsInTheDocument()
    {
        await Export();
        JsonNode document = JsonNode.Parse(File.ReadAllText(Companion))!;
        Assert.True(document["checkedArithmetic"]!.GetValue<bool>());
        Assert.Equal("TOOLS", document["symbols"]![0]!.GetValue<string>());
        var source = document["sources"]![0]!;
        source["path"] = FilePath("missing.zcs");
        File.WriteAllText(Companion, document.ToJsonString());
        await Run(0, "verify", Runner, "--library", Library);
        source["text"] = source["text"]!.GetValue<string>().Replace("checked(remaining - requested)", "remaining");
        File.WriteAllText(Companion, document.ToJsonString());
        Execution result = await Run(1, "verify", Runner, "--library", Library);
        Assert.Contains("ZPH2001", result.Output);
        Assert.Contains("missing.zcs", result.Output);
    }

    [Fact]
    public async Task DoesNotIssueOutputsAfterAMissingPrecondition()
    {
        await Export();
        string broken = FilePath("MissingGuard.zcs");
        File.WriteAllText(broken, File.ReadAllText(Runner).Replace("if (!ToolBudget.CanRun(approved, remaining, requested))",
            "if (requested > remaining)"));
        string output = FilePath("Unsafe.dll");
        Execution result = await Run(1, "build", broken, "--library", Library, "--export", "-o", output);
        Assert.Contains("ZPH2002", result.Output);
        Assert.Contains("ToolBudget.zcs", result.Output);
        Assert.False(File.Exists(output));
        Assert.False(File.Exists(output + ".zephyr.json"));
    }

    [Fact]
    public async Task RejectsStaleOrUnknownInputs()
    {
        await Export();
        string original = File.ReadAllText(Companion);
        await Run(2, "verify", Runner, "--library", Library, "--library", Library);
        JsonNode json = JsonNode.Parse(original)!;
        json["verified"] = true;
        File.WriteAllText(Companion, json.ToJsonString());
        await Run(2, "verify", Runner, "--library", Library);
        json.AsObject().Remove("verified");
        json["references"]![0]!["sha256"] = new string('0', 64);
        File.WriteAllText(Companion, json.ToJsonString());
        Assert.Contains("absent or has changed", (await Run(2, "verify", Runner, "--library", Library)).Error);
        File.WriteAllText(Companion, original);
        File.AppendAllText(Library, "stale");
        Assert.Contains("differs from its library companion", (await Run(2, "verify", Runner, "--library", Library)).Error);
        File.Delete(Companion);
        await Run(2, "verify", Runner, "--library", Library);
    }

    [Fact]
    public async Task ExportsATrustedBuildAndProtectsTheInputsFromOutputs()
    {
        await Run(0, "build", Policy, "-o", Library);
        await Run(0, "verify", Policy, "--binary", Library, "--export");
        await Run(0, "verify", Runner, "--library", Library);
        await Run(2, "verify", Runner, "--library", Library, "--report", Companion);
        await Run(2, "build", Runner, "--library", Library, "-o", Library);
        await Run(2, "verify", Policy, "--binary", Library, "--export", "--evidence", Companion);
        foreach (string command in new[] { "compare", "refine" })
        {
            string evidence = FilePath(command + ".json");
            string certificate = FilePath(command + ".rup.json");
            string[] args = [Runner, Runner, "--library", Library, "--evidence", evidence, "--certificate", certificate];
            await Run(0, [command, .. args]);
            await Run(0, ["replay", "--" + command, .. args]);
            Standalone(0, evidence, certificate);
        }
    }

    [Theory]
    [InlineData("build", "--exe", "--export", "-o", "Runner.dll")]
    [InlineData("verify", "--export")]
    [InlineData("verify", "--target", "linux-x64", "--library", "Input.dll")]
    [InlineData("watch", "--library", "Input.dll", "--target", "linux-arm64")]
    [InlineData("watch", "--export")]
    [InlineData("lock", "--export", "-o", "lock.json")]
    public async Task RejectsIncompatibleSwitches(params string[] arguments) =>
        await Run(2, [.. arguments, Runner]);
}
