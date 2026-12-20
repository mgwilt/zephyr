using System;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Zephyr.IntegrationTests;

public sealed class EvidenceTests : CliFixture
{
    [Fact]
    public async Task ChecksThePublicGuardOfASuppliedDllAndBindsItToReplay()
    {
        string source = Example("AgentWorkflow/Repair.zcs");
        string binary = FilePath("budget.dll");
        string archive = FilePath("guard.json");
        string[] common = [source, "--il", "--all", "--lock", Example("AgentWorkflow/contracts.lock.json")];

        Execution previous = await Run(0, "build", Example("AgentWorkflow/StaleGuard.zcs"), "--il", "--all", "-o", binary, "--json");
        Execution rejected = await Run(1, ["verify", .. common, "--binary", binary, "--evidence", archive, "--json"]);
        var error = Assert.Single(rejected.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH4003", error.GetProperty("code").GetString());
        Assert.Equal("0", error.GetProperty("counterexample").GetProperty("requested").GetString());
        Assert.False(File.Exists(archive));

        Execution accepted = await Run(0, ["build", .. common, "-o", binary, "--evidence", archive, "--json"]);
        var before = previous.Json.GetProperty("methods")[0];
        var after = accepted.Json.GetProperty("methods")[0];
        Assert.Equal(before.GetProperty("cilSha256").GetString(), after.GetProperty("cilSha256").GetString());
        Assert.NotEqual(before.GetProperty("guardSha256").GetString(), after.GetProperty("guardSha256").GetString());

        string[] replay = ["replay", .. common, "--binary", binary, "--evidence", archive];
        await Run(0, replay);
        var document = JsonNode.Parse(File.ReadAllText(archive))!;
        JsonNode method = document["methods"]![0]!;
        Assert.Contains(method["obligations"]!.AsArray(), o => o!["layer"]!.GetValue<string>() == "guard");
        method["guardSha256"] = before.GetProperty("guardSha256").GetString();
        File.WriteAllText(archive, document.ToJsonString());
        Assert.Contains("ZPH3002", (await Run(1, replay)).Output);
    }

    [Theory]
    [InlineData("--checked")]
    [InlineData("--all")]
    [InlineData("--define", "UNUSED")]
    public async Task RequiresIdenticalSettingsEvenWhenProofsCoincide(params string[] changed)
    {
        string source = Example("AgentWorkflow/Repair.zcs");
        string archive = FilePath("settings.json");
        await Run(0, "verify", source, "--evidence", archive);
        Assert.Contains("ZPH3002", (await Run(1, ["replay", source, "--evidence", archive, .. changed])).Output);
    }

    [Fact]
    public async Task NormalizesConditionalSymbolOrder()
    {
        string source = Example("AgentWorkflow/Repair.zcs");
        string archive = FilePath("settings.json");
        await Run(0, "verify", source, "--evidence", archive, "--define", "B", "--define", "A");
        await Run(0, "replay", source, "--evidence", archive, "--define", "A", "--define", "B");
    }

    [Fact]
    public async Task AReviewedLockCannotBeDroppedOrReplaced()
    {
        string source = Example("AgentWorkflow/Repair.zcs");
        string archive = FilePath("locked.json");
        string baseline = FilePath("contracts.lock.json");
        File.Copy(Example("AgentWorkflow/contracts.lock.json"), baseline);
        await Run(0, "verify", source, "--evidence", archive, "--lock", baseline);
        string[] replay = ["replay", source, "--evidence", archive];
        await Run(0, [.. replay, "--lock", baseline]);
        Assert.Contains("ZPH3002", (await Run(1, replay)).Output);

        File.AppendAllText(baseline, Environment.NewLine);
        Assert.Contains("ZPH3002", (await Run(1, [.. replay, "--lock", baseline])).Output);
    }

    [Theory]
    [InlineData("toolchain")]
    [InlineData("compilerInputs")]
    [InlineData("references")]
    [InlineData("sources")]
    public async Task ValidatesTheRecordedFiles(string group)
    {
        string source = Example("AgentWorkflow/Baseline.zcs");
        string archive = FilePath("metadata.json");
        await Run(0, "verify", source, "--evidence", archive);
        JsonNode document = JsonNode.Parse(File.ReadAllText(archive))!;
        Assert.Equal("zephyr.evidence/v2", document["schema"]!.GetValue<string>());
        Assert.Contains(document["toolchain"]!.AsArray(), file => file!["path"]!.GetValue<string>() == "Zephyr.Verification.dll");
        Assert.Contains(document["toolchain"]!.AsArray(), file => file!["path"]!.GetValue<string>().StartsWith("libz3.", StringComparison.Ordinal));
        Assert.True(document["compilerInputs"]!.AsArray().Count > document["sources"]!.AsArray().Count);
        document[group]![0]!["sha256"] = new string('a', 64);
        File.WriteAllText(archive, document.ToJsonString());
        Assert.Contains("ZPH3002", (await Run(1, "replay", source, "--evidence", archive)).Output);
    }

    [Fact]
    public async Task RejectsDuplicateJsonProperties()
    {
        string source = Example("AgentWorkflow/Repair.zcs");
        string archive = FilePath("metadata.json");
        await Run(0, "verify", source, "--evidence", archive);
        string original = File.ReadAllText(archive);
        File.WriteAllText(archive, original.Insert(1, "\"tool\":\"unknown\","));
        await Run(2, "replay", source, "--evidence", archive);
    }
}
