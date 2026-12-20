using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace Zephyr.IntegrationTests;

public sealed class CliTests : CliFixture
{
    [Theory]
    [InlineData("")]
    [InlineData("incomplete assembly")]
    public async Task RejectsMalformedCilAsAVerificationFailure(string contents)
    {
        string assembly = FilePath("policy.dll");
        File.WriteAllText(assembly, contents);
        Execution failure = await Run(1, "verify", Example("AgentWorkflow/Repair.zcs"), "--il", "--binary", assembly, "--json");
        Assert.Equal("ZPH4001", failure.Json.GetProperty("diagnostics")[0].GetProperty("code").GetString());
        Assert.Empty(failure.Json.GetProperty("methods").EnumerateArray());
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("--help")]
    public async Task SupportsDiscovery(string option)
    {
        Execution execution = await Run(0, option);
        Assert.NotEmpty(execution.Output);
        Assert.Empty(execution.Error);
    }

    [Theory]
    [InlineData("verify", "--unknown")]
    [InlineData("verify", "--timeout", "-1")]
    [InlineData("verify", "--max-paths", "0")]
    [InlineData("verify", "nonexistent.zcs")]
    [InlineData("verify", "--format", "xml")]
    [InlineData("lock", "anything.cs")]
    [InlineData("explain", "ZPH9999")]
    [InlineData("explain", "ZPH2001", "--il")]
    [InlineData("lower", "input.zcs", "--lock", "ignored.json")]
    [InlineData("lower", "input.zcs", "--report", "ignored.json")]
    [InlineData("replay", "hello.cs")]
    public async Task InvalidOptionsReturnUsageError(params string[] arguments)
    {
        Assert.NotEmpty((await Run(2, arguments)).Error);
    }

    [Theory]
    [InlineData("--format", "text", "--json")]
    [InlineData("--max-paths", "5", "--max-paths", "10")]
    [InlineData("--lock", "reviewed.json", "--lock", "replacement.json")]
    [InlineData("-o", "first.dll", "--output", "second.dll")]
    public async Task RejectsRepeatedOptionsAndAliases(params string[] flags)
    {
        var result = await Run(2, ["build", Example("AgentWorkflow/Repair.zcs"), .. flags]);
        Assert.Contains("only once", result.Error);
    }

    [Fact]
    public async Task ReservesImplicitArtifactsBeforeWritingAnyOutput()
    {
        string source = Example("AgentWorkflow/Repair.zcs");
        string output = FilePath("test.dll");
        string dependency = FilePath("Zephyr.Contracts.dll");
        await Run(2, "build", source, "-o", output, "--report", dependency);
        await Run(2, "build", source, "-o", dependency);
        await Run(2, "build", source, "-o", output, "--exe", "--evidence", FilePath("test.runtimeconfig.json"));
        await Run(2, "native", source, "-o", FilePath("test.o"), "--report", FilePath("test.h"));
        if (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
        {
            await Run(2, "build", source, "-o", output, "--evidence", FilePath("TEST.DLL"));
        }

        Assert.False(File.Exists(output));
        Assert.False(File.Exists(dependency));
    }

    [Fact]
    public async Task RejectsAmbiguousBuildRequestsAndProtectsTheInputList()
    {
        string request = FilePath("build.txt");
        string data = "source=" + Example("AgentWorkflow/Repair.zcs") + "\nchecked=true\n";
        File.WriteAllText(request, data);
        await Run(2, "lower", "--build-request", request, "-o", request);
        Assert.Equal(data, File.ReadAllText(request));
        await Run(2, "verify", "--build-request", request, "--define", "DEBUG");
        File.AppendAllText(request, "checked=false\n");
        await Run(2, "verify", "--build-request", request);
        File.WriteAllText(request, data.Replace("checked=true", "checked=maybe"));
        await Run(2, "verify", "--build-request", request);
    }

    [Fact]
    public async Task WritesSarifAndJsonOnFailure()
    {
        string report = FilePath("run.json");
        Execution run = await Run(1, "verify", Example("Counterexamples/OffByOne.zcs"), "--format", "sarif", "--report", report);
        Assert.Equal("2.1.0", run.Json.GetProperty("version").GetString());
        Assert.Equal("ZPH2005", run.Json.GetProperty("runs")[0].GetProperty("results")[0].GetProperty("ruleId").GetString());
        JsonElement json = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(report));
        Assert.False(json.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task DoesNotPublishAFailedBuild()
    {
        string output = FilePath("Candidate.dll");
        string evidence = FilePath("Candidate.json");
        await Run(1, "build", Example("AgentWorkflow/Regression.zcs"), "-o", output, "--evidence", evidence);
        Assert.False(File.Exists(output));
        Assert.False(File.Exists(evidence));
    }

    [Fact]
    public async Task LoweredFileIsCompilable()
    {
        string path = FilePath("lowered.cs");
        await Run(0, "lower", Example("AgentWorkflow/Repair.zcs"), "-o", path);
        Assert.Contains("global::Zephyr.Contract.Ensures", File.ReadAllText(path));
        await Run(0, "verify", path, "--il");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplaysAndRejectsTamperedEvidence(bool il)
    {
        string source = Example("AgentWorkflow/Repair.zcs");
        string output = FilePath("Grant.dll");
        string evidence = FilePath("grant.proof.json");
        string[] flags = il ? ["--il"] : [];
        await Run(0, ["build", source, "-o", output, "--evidence", evidence, .. flags]);
        string[] replay = ["replay", source, "--binary", output, "--evidence", evidence, .. flags];
        await Run(0, replay);
        string json = File.ReadAllText(evidence);
        Assert.Contains("(assert", json);
        File.WriteAllText(evidence, json.Replace("(assert", "(assert false) (assert", StringComparison.Ordinal));
        Assert.Contains("ZPH3002", (await Run(1, replay)).Output);
        File.WriteAllText(evidence, json);
        File.AppendAllText(output, "modified");
        Assert.Contains("ZPH3002", (await Run(1, replay)).Output);
    }

    [Fact]
    public async Task LockDetectsAChangedConstantAndRemovedVerificationBoundary()
    {
        string source = FilePath("code.zcs");
        string baseline = FilePath("contract.json");
        const string Code = """
            public static class C
            {
                private const int Max = 10;
                static verified int Limit(int n) ensures result <= Max; => System.Math.Min(n, Max);
            }
            """;
        File.WriteAllText(source, Code);
        await Run(0, "lock", source, "-o", baseline);
        await Run(2, "lock", source, "-o", baseline);
        File.WriteAllText(source, Code.Replace("10", "11"));
        Assert.Contains("ZPH3001", (await Run(1, "verify", source, "--lock", baseline)).Output);
        File.WriteAllText(source, "public static class C { static int Limit(int n) => n; }");
        Assert.Contains("ZPH3001", (await Run(1, "verify", source, "--lock", baseline)).Output);
    }
}
