using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Zephyr.IntegrationTests;

public sealed class RefinementTests : CliFixture
{
    private static string Input(string name) => Example("AgentUpgrade/" + name + ".zcs");
    private static string Lock => Example("AgentUpgrade/contracts.lock.json");

    [Fact]
    public async Task ChecksTheReviewedSideAndReportsProposedChangesSeparately()
    {
        string report = FilePath("changes.json");
        Execution accepted = await Run(0, "refine", Input("Reviewed"), Input("Expanded"), "--lock", Lock,
            "--all", "--il", "--report", report, "-v");
        Assert.Contains("contract refinement and CIL", accepted.Output);
        Assert.Contains("  + global::Zephyr.Contract.Ensures", accepted.Output);
        JsonElement review = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(report));
        Assert.Equal("refinement+cil", review.GetProperty("target").GetString());
        JsonElement method = review.GetProperty("methods")[0];
        Assert.Equal("clauses", method.GetProperty("reviewedChange").GetProperty("kind").GetString());
        string?[] layers = method.GetProperty("obligations").EnumerateArray()
            .Select(o => o.GetProperty("layer").GetString()).Distinct().ToArray();
        Assert.Equal(new[] { "reference", "source", "cil", "refinement" }, layers);
        await Run(1, "verify", Input("Expanded"), "--lock", Lock);
        Execution swapped = await Run(1, "refine", Input("Weakened"), Input("Expanded"), "--lock", Lock, "--json");
        Assert.Equal("ZPH3001", swapped.Json.GetProperty("diagnostics")[0].GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("Restricted", "ZPH3003")]
    [InlineData("Weakened", "ZPH3004")]
    public async Task RejectsIndividuallyProvableProposals(string proposal, string code)
    {
        await Run(0, "verify", Input(proposal), "--all", "--il");
        Execution failed = await Run(1, "refine", Input("Reviewed"), Input(proposal), "--lock", Lock, "--json");
        Assert.Equal("refinement", failed.Json.GetProperty("target").GetString());
        JsonElement issue = failed.Json.GetProperty("diagnostics")[0];
        Assert.Equal(code, issue.GetProperty("code").GetString());
        Assert.EndsWith(proposal + ".zcs", issue.GetProperty("location").GetProperty("path").GetString());
        Assert.EndsWith("Reviewed.zcs", issue.GetProperty("related").GetProperty("path").GetString());
        JsonElement witness = issue.GetProperty("counterexample");
        int Read(string key) => int.Parse(witness.GetProperty(key).GetString()!);
        if (proposal == "Restricted")
        {
            Assert.InRange(Read("requested"), 513, 1000);
        }
        else
        {
            Assert.True(Read("$allowedResult") > Read("available"));
            Assert.InRange(Read("$allowedResult"), 0, Read("requested"));
        }

        await Run(0, "explain", code);
    }

    [Fact]
    public async Task RejectsUnsupportedArityAndOutputModes()
    {
        string baseline = Input("Reviewed");
        string replacement = Input("Expanded");
        await Run(2, "refine", baseline);
        await Run(2, "refine", baseline, replacement, "--evidence", FilePath("evidence.json"));
        await Run(2, "refine", baseline, replacement, "-o", FilePath("artifact.dll"));
        await Run(2, "refine", baseline, replacement, "--binary", FilePath("artifact.dll"), "--il");
    }
}
