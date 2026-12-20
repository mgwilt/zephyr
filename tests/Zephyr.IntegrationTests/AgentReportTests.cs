using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Zephyr.Mcp;

namespace Zephyr.IntegrationTests;

public sealed class AgentReportTests : CliFixture
{
    [Fact]
    public async Task CliAndMcpExposeBothSidesOfAnUndeclaredInfluence()
    {
        string source = File.ReadAllText(Example("AgentTelemetry/Policy/Dashboard.zcs"))
            .Replace("return 2;", "return item.RequestId == 42 ? (byte)7 : (byte)2;");
        string path = FilePath("Dashboard.zcs");
        File.WriteAllText(path, source);
        string review = Example("AgentTelemetry/contracts.lock.json");
        using var tools = new VerificationTools();
        var service = await tools.VerifyAsync([new VirtualSource("Dashboard.zcs", source)], default,
            JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(review)), checkIl: true, checkedArithmetic: true);
        var cli = await Run(1, "verify", path, "--all", "--checked", "--il", "--lock", review, "--format", "agent");
        foreach (JsonElement report in new[] { cli.Json, service.StructuredContent!.Value })
        {
            Assert.False(report.GetProperty("success").GetBoolean());
            JsonElement diagnostics = report.GetProperty("diagnostics");
            Assert.Contains(diagnostics.EnumerateArray(), d => d.GetProperty("code").GetString() == "ZPH1008");
            JsonElement error = Assert.Single(diagnostics.EnumerateArray(), d => d.GetProperty("code").GetString() == "ZPH2021");
            JsonElement pair = error.GetProperty("counterexample");
            string? Field(string name) => pair.GetProperty(name).GetString();
            Assert.Equal("1", Field("$observation"));
            Assert.Equal(Field("$observation"), Field("$otherObservation"));
            Assert.Equal("true", Field("item.Allowed"));
            Assert.Equal("true", Field("$other.item.Allowed"));
            Assert.NotEqual(Field("$result"), Field("$otherResult"));
            Assert.Equal(Field("item.RequestId") == "42" ? "7" : "2", Field("$result"));
            Assert.Equal(Field("$other.item.RequestId") == "42" ? "7" : "2", Field("$otherResult"));
        }
    }

    [Theory]
    [InlineData("Repair", 0)]
    [InlineData("Weakened", 1)]
    [InlineData("Regression", 1)]
    public async Task SummaryPreservesEveryDiagnosticAndTheFullReport(string name, int exit)
    {
        string report = FilePath("complete.json");
        string evidence = FilePath("evidence.json");
        string review = Example("AgentWorkflow/contracts.lock.json");
        Execution run = await Run(exit, "verify", Example($"AgentWorkflow/{name}.zcs"), "--all", "--il",
            "--lock", review, "--format", "agent", "--report", report, "--evidence", evidence);
        JsonElement summary = run.Json;
        JsonElement full = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(report));
        Assert.DoesNotContain('\n', run.Output.TrimEnd());
        Assert.Equal("zephyr.agent/v1", summary.GetProperty("schema").GetString());
        Assert.Equal("zephyr.verification/v1", full.GetProperty("schema").GetString());
        foreach (string field in new[] { "success", "target", "statistics", "diagnostics" })
        {
            Assert.True(JsonElement.DeepEquals(full.GetProperty(field), summary.GetProperty(field)), field);
        }

        JsonElement files = summary.GetProperty("files");
        Assert.Equal(report, files.GetProperty("report").GetString());
        Assert.Equal(review, files.GetProperty("lock").GetString());
        Assert.Equal(exit == 0, files.TryGetProperty("evidence", out _));
        Assert.Equal(exit == 0, File.Exists(evidence));

        var selected = Assert.Single(summary.GetProperty("methods").EnumerateArray());
        var detail = Assert.Single(full.GetProperty("methods").EnumerateArray());
        Assert.False(selected.TryGetProperty("checks", out _));
        Assert.Equal(detail.GetProperty("obligations").GetArrayLength(), selected.GetProperty("obligations").GetInt32());
        Assert.Equal(detail.GetProperty("contractHash").GetString(), selected.GetProperty("contractHash").GetString());
        if (exit == 0)
        {
            Assert.Equal(detail.GetProperty("guardSha256").GetString(), selected.GetProperty("guardSha256").GetString());
            Assert.Contains(detail.GetProperty("obligations").EnumerateArray(),
                item => item.GetProperty("layer").GetString() == "guard" && item.TryGetProperty("query", out _));
        }
    }

    [Fact]
    public async Task SummaryKeepsTheProposedChangeAfterSuccessfulRefinement()
    {
        Execution run = await Run(0, "refine", Example("AgentUpgrade/Reviewed.zcs"), Example("AgentUpgrade/Expanded.zcs"),
            "--all", "--il", "--format", "agent", "--lock", Example("AgentUpgrade/contracts.lock.json"));
        JsonElement method = run.Json.GetProperty("methods")[0];
        Assert.Equal("clauses", method.GetProperty("reviewedChange").GetProperty("kind").GetString());
        Assert.Equal("refinement+cil", run.Json.GetProperty("target").GetString());
    }

    [Fact]
    public async Task FailedVerificationNeverAdvertisesAStaleArtifact()
    {
        string image = FilePath("kernel.dll");
        string evidence = FilePath("kernel.json");
        string certificate = FilePath("kernel.rup.json");
        string[] options = ["--all", "--il", "--format", "agent", "--evidence", evidence,
            "--certificate", certificate, "-o", image];
        Execution success = await Run(0, ["build", Example("AgentWorkflow/Repair.zcs"), .. options]);
        JsonElement published = success.Json.GetProperty("files");
        Assert.Equal(image, published.GetProperty("artifact").GetString());
        Assert.Equal(evidence, published.GetProperty("evidence").GetString());
        Assert.Equal(certificate, published.GetProperty("certificate").GetString());

        Execution failure = await Run(1, ["build", Example("AgentWorkflow/Regression.zcs"), .. options]);
        Assert.False(failure.Json.GetProperty("success").GetBoolean());
        Assert.Empty(failure.Json.GetProperty("files").EnumerateObject());
        Assert.True(File.Exists(image));
    }

    [Fact]
    public async Task CheckedArithmeticMatchesVirtualAndFilesystemInputs()
    {
        const string Source = "static class A { static verified int Add(int x) => x + 1; }";
        string path = FilePath("checked.zcs");
        File.WriteAllText(path, Source);
        VirtualSource[] sources = [new("checked.zcs", Source)];
        using var tools = new VerificationTools();
        var plain = await tools.VerifyAsync(sources, default);
        Assert.True(plain.StructuredContent!.Value.GetProperty("success").GetBoolean());
        Execution cli = await Run(1, "verify", path, "--all", "--checked", "--format", "agent");
        var service = await tools.VerifyAsync(sources, default, checkedArithmetic: true);
        var response = service.StructuredContent!.Value;
        Assert.False(response.GetProperty("success").GetBoolean());
        Assert.True(JsonElement.DeepEquals(cli.Json.GetProperty("statistics"), response.GetProperty("statistics")));
        foreach (JsonElement report in new[] { cli.Json, response })
        {
            var diagnostic = Assert.Single(report.GetProperty("diagnostics").EnumerateArray());
            Assert.Equal("ZPH2003", diagnostic.GetProperty("code").GetString());
            Assert.Equal("2147483647", diagnostic.GetProperty("counterexample").GetProperty("x").GetString());
        }

        var contracts = await tools.ContractsAsync(sources, default, checkedArithmetic: true);
        Assert.False(contracts.StructuredContent!.Value.TryGetProperty("contractLock", out _));
        var comparison = await tools.CompareAsync(sources, sources, default, checkedArithmetic: true);
        var refinement = await tools.RefineAsync(sources, sources, default, checkedArithmetic: true);
        Assert.All(new[] { comparison, refinement }, result =>
            Assert.False(result.StructuredContent!.Value.GetProperty("success").GetBoolean()));
    }

    [Fact]
    public async Task RejectedEditsAndProposedLocksLeaveTheLastAcceptedSnapshotAvailable()
    {
        using var tools = new VerificationTools();
        VirtualSource[] Policy(string file) => [new("Policy.zcs", File.ReadAllText(Example($"AgentWorkflow/{file}.zcs")))];
        VirtualSource[] approved = Policy("Repair");
        VirtualSource[] edit = Policy("Weakened");
        JsonElement review = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Example("AgentWorkflow/contracts.lock.json")));
        var first = await tools.VerifyAsync(approved, default, review);
        Assert.True(first.StructuredContent!.Value.GetProperty("success").GetBoolean());
        var rejected = await tools.VerifyAsync(edit, default, review);
        Assert.False(rejected.StructuredContent!.Value.GetProperty("success").GetBoolean());
        var proposed = await tools.ContractsAsync(edit, default);
        Assert.True(proposed.StructuredContent!.Value.TryGetProperty("contractLock", out JsonElement other));
        var mismatch = await tools.VerifyAsync(approved, default, other);
        Assert.False(mismatch.StructuredContent!.Value.GetProperty("success").GetBoolean());

        var restored = await tools.VerifyAsync(approved, default, review);
        JsonElement result = restored.StructuredContent!.Value;
        Assert.True(result.GetProperty("success").GetBoolean());
        Assert.Equal(1, result.GetProperty("statistics").GetProperty("reused").GetInt32());
        Assert.True(result.GetProperty("methods")[0].GetProperty("reused").GetBoolean());

        var comparison = await tools.CompareAsync(edit, edit, default, review, includeObligations: true);
        var changed = comparison.StructuredContent!.Value;
        Assert.Equal("ZPH3001", changed.GetProperty("diagnostics")[0].GetProperty("code").GetString());
        Assert.Contains(changed.GetProperty("methods")[0].GetProperty("checks").EnumerateArray(),
            check => check.GetProperty("layer").GetString() == "comparison");
    }
}
