using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Zephyr.ProofChecking;

namespace Zephyr.IntegrationTests;

public sealed class ReviewEvidenceTests : CliFixture
{
    private string Archive => FilePath("review.json");
    private string Proof => FilePath("review.rup.json");
    private string Binary => FilePath("Candidate.dll");

    [Theory]
    [InlineData("compare", "AgentWorkflow", "Baseline", "Repair", "equivalence")]
    [InlineData("compare", "AgentBufferReview", "Reference", "Reverse", "equivalence")]
    [InlineData("compare", "AgentBufferReview", "Fill", "Reference", "equivalence")]
    [InlineData("refine", "AgentUpgrade", "Reviewed", "Expanded", "refinement+cil")]
    public async Task ChecksBothRevisionsAndTheExactCandidate(string command, string folder,
        string oldName, string newName, string target)
    {
        string baseline = Example(Path.Combine(folder, oldName + ".zcs"));
        string candidate = Example(Path.Combine(folder, newName + ".zcs"));
        string review = Example(Path.Combine(folder, "contracts.lock.json"));
        string report = FilePath("report.json");
        string[] args = [baseline, candidate, "--all", "--evidence", Archive, "--lock", review];
        string[] replay = ["replay", "--" + command, .. args, "--binary", Binary];
        var run = await Run(0, [command, .. args, "--certificate", Proof, "-o", Binary,
            "--report", report, "--format", "agent", "--jobs", "1"]);
        JsonElement files = run.Json.GetProperty("files");
        Assert.Equal(Archive, files.GetProperty("evidence").GetString());
        Assert.Equal(Proof, files.GetProperty("certificate").GetString());
        Assert.Equal(Binary, files.GetProperty("artifact").GetString());
        Assert.Equal(target, JsonNode.Parse(File.ReadAllBytes(report))!["target"]!.GetValue<string>());
        JsonNode issued = ReadArchive();
        Assert.Equal("zephyr.evidence/v3", issued["schema"]!.GetValue<string>());
        Assert.Equal(command, issued["review"]!["kind"]!.GetValue<string>());
        Assert.Equal(baseline, Path.GetFullPath(issued["review"]!["sources"]![0]!["path"]!.GetValue<string>()));
        Assert.Equal(candidate, Path.GetFullPath(issued["sources"]![0]!["path"]!.GetValue<string>()));

        var checkedReview = await Run(0, [.. replay, "--certificate", Proof, "--json", "--jobs", "4"]);
        Assert.Equal(target, checkedReview.Json.GetProperty("target").GetString());
        JsonElement standalone = Standalone(0, Archive, Proof, "--lock", review, "--binary", Binary);
        Assert.Equal(command, standalone.GetProperty("reviewKind").GetString());
        Assert.Equal(command == "compare" ? 2 : 3, standalone.GetProperty("domains").GetInt32());
        Standalone(1, Archive, Proof, "--binary", Binary);
        Standalone(1, Archive, Proof, "--lock", review);
        await Run(1, ["replay", "--" + command, .. args, "--il"]);
        await Run(1, "replay", "--" + command, baseline, candidate, "--all", "--evidence", Archive, "--binary", Binary);
        File.AppendAllText(Binary, "unreviewed");
        Standalone(1, Archive, Proof, "--lock", review, "--binary", Binary);
        Assert.Contains("ZPH3002", (await Run(1, [.. replay, "--certificate", Proof])).Output);
    }

    [Fact]
    public async Task ReplaysTheOutboxWithDifferentInductionStructures()
    {
        string original = Example("AgentOutbox/Policy");
        string replacement = Example("AgentOutbox/Bulk");
        string review = Example("AgentOutbox/contracts.lock.json");
        string[] args = ["--all", "--checked", "--lock", review, "--evidence", Archive, "--certificate", Proof,
            .. ProofTimeout];
        foreach ((string before, string after) in new[] { (original, replacement), (replacement, original) })
        {
            await Run(0, ["compare", before, after, .. args, "-o", Binary, "--jobs", "1"]);
            await Run(0, ["replay", "--compare", before, after, .. args, "--binary", Binary, "--jobs", "4"]);
            var standalone = Standalone(0, Archive, Proof, "--lock", review, "--binary", Binary);
            Assert.Equal(6, standalone.GetProperty("domains").GetInt32());
        }
    }

    [Fact]
    public async Task PinsBothSourcesEvenIfTheFormulasAreUnchanged()
    {
        string baseline = FilePath("before.zcs");
        string candidate = FilePath("after.zcs");
        File.Copy(Example("AgentWorkflow/Baseline.zcs"), baseline);
        File.Copy(Example("AgentWorkflow/Repair.zcs"), candidate);
        string[] args = [baseline, candidate, "--evidence", Archive];
        await Run(0, ["compare", .. args]);
        await Run(0, ["replay", "--compare", .. args]);
        foreach (string path in new[] { baseline, candidate })
        {
            string text = File.ReadAllText(path);
            File.AppendAllText(path, "\n// New revision\n");
            Assert.Contains("ZPH3002", (await Run(1, ["replay", "--compare", .. args])).Output);
            File.WriteAllText(path, text);
        }

        await Run(1, ["replay", "--refine", .. args, "--il"]);
        await Run(1, "replay", candidate, "--evidence", Archive, "--il");
        await Run(1, "replay", "--compare", candidate, baseline, "--evidence", Archive);
        await Run(0, "verify", candidate, "--il", "--evidence", Archive);
        await Run(1, ["replay", "--compare", .. args]);
    }

    [Fact]
    public async Task SourceOnlyRefinementPinsTheReviewedInputsAndContractChange()
    {
        string[] args = [Example("AgentUpgrade/Reviewed.zcs"), Example("AgentUpgrade/Expanded.zcs"), "--all",
            "--evidence", Archive, "--lock", Example("AgentUpgrade/contracts.lock.json")];
        await Run(0, ["refine", .. args, "--certificate", Proof]);
        await Run(0, ["replay", "--refine", .. args, "--certificate", Proof]);
        Standalone(0, Archive, Proof, "--lock", Example("AgentUpgrade/contracts.lock.json"));
        byte[] issued = File.ReadAllBytes(Archive);
        Action<JsonNode>[] edits =
        [
            x => x["review"]!["kind"] = "compare",
            x => x["review"]!["compilerInputs"]![0]!["sha256"] = new string('a', 64),
            x => x["review"]!["references"]![0]!["path"] = "different.dll",
            x => x["settings"]!["checkedArithmetic"] = true,
            x => x["methods"]![0]!["reviewedDependencies"]!.AsArray().Add("unknown"),
            x => x["methods"]![0]!["reviewedChange"]!["removed"]![0] = "weaker",
            x => x["methods"]![0]!["reviewedChange"]!["added"]!.AsArray().Clear(),
            x => x["methods"]![0]!["obligations"]![0]!["query"] = "(assert true)"
        ];
        foreach (Action<JsonNode> edit in edits)
        {
            JsonNode copy = JsonNode.Parse(issued)!;
            edit(copy);
            File.WriteAllText(Archive, copy.ToJsonString());
            Assert.Contains("ZPH3002", (await Run(1, ["replay", "--refine", .. args])).Output);
        }

        Assert.Contains("ZPH3008", (await Run(1, ["replay", "--refine", .. args, "--certificate", Proof])).Output);
    }

    [Theory]
    [InlineData("compare")]
    [InlineData("refine")]
    public async Task RetainsBothProofGraphsWhenPrivateLemmasShareAName(string command)
    {
        string program = Example("AgentLemmas/Reservations.zcs");
        string[] args = [program, program, "--evidence", Archive, "--certificate", Proof];
        await Run(0, [command, .. args]);
        await Run(0, ["replay", "--" + command, .. args]);
        Standalone(0, Archive, Proof);
        JsonArray methods = ReadArchive()["methods"]!.AsArray();
        string caller = methods[0]!["dependencies"]![0]!.GetValue<string>();
        string original = methods[0]!["reviewedDependencies"]![0]!.GetValue<string>();
        Assert.Equal("$reference." + caller, original);
        Assert.Contains(methods, m => m!["method"]!.GetValue<string>() == caller);
        Assert.Contains(methods, m => m!["method"]!.GetValue<string>() == original);
        RejectShape(x => x["methods"]!.AsArray().RemoveAt(3));
        RejectShape(x => x["methods"]!.AsArray().RemoveAt(2));
        RejectShape(x => x["methods"]![0]!["reviewedDependencies"]![0] = caller);
        RejectShape(x => x["methods"]![0]!["isLemma"] = true);
        RejectShape(x => x["methods"]![0]!["isLemma"] = false, "reference");
        RejectShape(x => x["review"]!["kind"] = command == "compare" ? "refine" : "compare");
        RejectShape(x => x["review"]!["sources"]!.AsArray().Clear());
        RejectShape(x => x["review"]!["compilerInputs"]![0]!["sha256"] = "abc");
        RejectShape(x => x["schema"] = "zephyr.evidence/v2");
        RejectShape(x => x["nativeTarget"] = "LinuxX64");
    }

    [Theory]
    [InlineData("compare", "AgentWorkflow/Baseline.zcs", "AgentWorkflow/Regression.zcs")]
    [InlineData("refine", "AgentUpgrade/Reviewed.zcs", "AgentUpgrade/Weakened.zcs")]
    public async Task FailedProposalLeavesTheLastGoodArtifactsIntact(string command, string oldName, string newName)
    {
        string[] outputs = [Binary, Archive, Proof, Binary + ".zephyr.json"];
        foreach (string file in outputs)
        {
            File.WriteAllText(file, "last good");
        }

        await Run(1, command, Example(oldName), Example(newName), "-o", Binary, "--export",
            "--evidence", Archive, "--certificate", Proof);
        Assert.All(outputs, file => Assert.Equal("last good", File.ReadAllText(file)));
    }

    [Fact]
    public async Task RejectsAmbiguousOrIncompatibleOptions()
    {
        string program = Example("AgentUpgrade/Reviewed.zcs");
        await Run(2, "replay", "--compare", "--refine", program, program, "--evidence", Archive);
        await Run(2, "verify", "--compare", program, program);
        await Run(2, "replay", "--compare", program, "--evidence", Archive);
        await Run(2, "replay", "--refine", program, program, "--target", "linux-x64", "--evidence", Archive);
        await Run(2, "compare", program, program, "--build-request", "build.json");
        await Run(2, "compare", program, program, "--evidence", Binary, "-o", Binary);
        await Run(2, "refine", program, program, "--certificate", Archive, "--evidence", Archive);
        Assert.False(File.Exists(Binary));
        Assert.False(File.Exists(Archive));
    }

    private JsonNode ReadArchive() => JsonNode.Parse(File.ReadAllBytes(Archive))!;

    private void RejectShape(Action<JsonNode> edit, string? removedLayer = null)
    {
        JsonNode copy = ReadArchive();
        edit(copy);
        if (removedLayer != null)
        {
            JsonArray checks = copy["methods"]![0]!["obligations"]!.AsArray();
            foreach (var check in checks.Where(c => c!["layer"]!.GetValue<string>() == removedLayer).ToList())
            {
                checks.Remove(check);
            }
        }

        Assert.Throws<CertificateException>(() => EvidenceQueries.Parse(JsonSerializer.SerializeToUtf8Bytes(copy)));
    }
}
