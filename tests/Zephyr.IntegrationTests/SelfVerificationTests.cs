using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Zephyr.CommandLine;

namespace Zephyr.IntegrationTests;

public sealed class SelfVerificationTests : CliFixture
{
    [Fact]
    public void BuildChecksEveryLockedCompilerKernelIncludingTheChecker()
    {
        string configuration = typeof(Program).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        string reports = Path.Combine(Root, "artifacts", "reports", "self", configuration.ToLowerInvariant());
        string[] directories = Directory.GetDirectories(Path.Combine(Root, "src", "Compilers"), "Verified*", SearchOption.AllDirectories);
        var covered = new HashSet<(string Assembly, string Method)>();
        Assert.Contains(directories, path => Path.GetFileName(Path.GetDirectoryName(path)) == "Zephyr.ProofChecking");
        foreach (string directory in directories)
        {
            string project = Directory.GetParent(directory)!.Name;
            string assembly = project == "Zephyr.CommandLine" ? "zephyr" : project;
            string group = assembly + Path.GetFileName(directory)["Verified".Length..];
            JsonElement reviewed = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(directory, "contracts.lock.json")));
            JsonElement report = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(reports, group + ".json")));
            Assert.True(report.GetProperty("success").GetBoolean());
            Assert.Equal("csharp+cil", report.GetProperty("target").GetString());
            var contracts = reviewed.GetProperty("methods").EnumerateArray().ToDictionary(
                entry => entry.GetProperty("method").GetString()!, entry => entry.GetProperty("contractHash").GetString());
            Assert.NotEmpty(contracts);
            foreach (JsonElement method in report.GetProperty("methods").EnumerateArray())
            {
                string name = method.GetProperty("method").GetString()!;
                Assert.True(covered.Add((assembly, name)), $"Duplicate proof group for {name} in {assembly}.");
                Assert.True(contracts.Remove(name, out string? contract));
                Assert.Equal(contract, method.GetProperty("contractHash").GetString());
                Assert.True(method.GetProperty("verified").GetBoolean());
                Assert.False(method.GetProperty("reused").GetBoolean());
                Assert.Equal(64, method.GetProperty("cilSha256").GetString()!.Length);
                Assert.Contains(method.GetProperty("obligations").EnumerateArray(),
                    item => item.GetProperty("kind").GetString() == "domain" && item.GetProperty("outcome").GetString() == "sat");
            }

            Assert.Empty(contracts);
        }
    }

    private string CopyVerifierSources() => CopyCompilerSources("Verification", "Zephyr.Verification");

    private string CopyCompilerSources(string area, string project, string group = "Verified")
    {
        string directory = Path.Combine(Root, "src", "Compilers", area, project, group);
        foreach (string source in Directory.GetFiles(directory, "*.zcs"))
        {
            File.Copy(source, FilePath(Path.GetFileName(source)));
        }

        return Path.Combine(directory, "contracts.lock.json");
    }

    [Fact]
    public async Task RejectsPackingTheHighHalfOverALowerField()
    {
        string reviewed = CopyVerifierSources();
        string candidate = FilePath("BufferLayout.zcs");
        File.WriteAllText(candidate, File.ReadAllText(candidate).Replace(
            "int shift = bit & 63;", "int shift = bit & 31;", StringComparison.Ordinal));
        Execution broken = await Run(1, "verify", FilePath("."), "--all", "--lock", reviewed, "--format", "agent");
        JsonElement failure = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", failure.GetProperty("code").GetString());
        Assert.Contains("BufferLayout.Field", failure.GetProperty("method").GetString());
        JsonElement example = failure.GetProperty("counterexample");
        int index = int.Parse(example.GetProperty("index").GetString()!);
        int width = int.Parse(example.GetProperty("width").GetString()!);
        Assert.InRange(index * width % 64, 32, 63);
    }

    [Fact]
    public async Task RejectsExtensionFromTheLeastSignificantLiteral()
    {
        string reviewed = CopyCompilerSources("Proofs", "Zephyr.ProofChecking", "Verified.Words");
        string candidate = FilePath("WordBits.zcs");
        File.WriteAllText(candidate, File.ReadAllText(candidate).Replace(
            "Fill(signed ? input[^1]", "Fill(signed ? input[0]", StringComparison.Ordinal));
        Execution broken = await Run(1, "verify", FilePath("."), "--all", "--il", "--lock", reviewed, "--format", "agent");
        JsonElement failure = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", failure.GetProperty("code").GetString());
        Assert.Contains("WordBits.Extend", failure.GetProperty("method").GetString());
        Assert.Equal("true", failure.GetProperty("counterexample").GetProperty("signed").GetString());
    }

    [Fact]
    public async Task RejectsIncorrectPowerAndShiftOptimizations()
    {
        string review = CopyCompilerSources("Proofs", "Zephyr.ProofChecking", "Verified.Words");
        string path = FilePath("WordBits.zcs");
        string edits = File.ReadAllText(path)
            .Replace("ones++;", "ones = 1;", StringComparison.Ordinal)
            .Replace("output[power..].Fill(-1);", "output[power..].Fill(1);", StringComparison.Ordinal)
            .Replace("return !left && signed ? word[^1]", "return !left && signed ? word[0]", StringComparison.Ordinal)
            .Replace("Math.Min(width, distance * 2)", "Math.Min(width, distance + 1)", StringComparison.Ordinal);
        File.WriteAllText(path, edits);
        var result = await Run(1, "verify", FilePath("."), "--all", "--il", "--lock", review, "--format", "agent");
        var issues = result.Json.GetProperty("diagnostics").EnumerateArray().ToArray();
        Assert.Equal(4, issues.Length);
        Assert.All(issues, issue =>
        {
            string method = issue.GetProperty("method").GetString()!;
            Assert.Equal(method.Contains(".PowerOfTwo(", StringComparison.Ordinal) ? "ZPH2009" : "ZPH2001",
                issue.GetProperty("code").GetString());
        });
        JsonElement Witness(string name) => Assert.Single(issues,
            issue => issue.GetProperty("method").GetString()!.Contains("." + name + "(", StringComparison.Ordinal))
                .GetProperty("counterexample");
        Assert.True(int.Parse(Witness("PowerOfTwo").GetProperty("word.Length").GetString()!) >= 2);
        Assert.Equal("true", Witness("DivideByPowerOfTwo").GetProperty("remainder").GetString());
        Assert.Equal("true", Witness("ShiftedLiteral").GetProperty("signed").GetString());
        Assert.True(int.Parse(Witness("NextDistance").GetProperty("distance").GetString()!) >= 2);
    }

    [Fact]
    public async Task RejectsRelaxedEvidenceAlphabet()
    {
        string review = CopyCompilerSources("Proofs", "Zephyr.ProofChecking");
        string path = FilePath("EvidenceFormat.zcs");
        File.WriteAllText(path, File.ReadAllText(path).Replace("or >= 'a' and <= 'f'", "or >= 'a' and <= 'g'",
            StringComparison.Ordinal));
        var result = await Run(1, "verify", FilePath("."), "--all", "--il", "--lock", review, "--format", "agent");
        var issue = Assert.Single(result.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2009", issue.GetProperty("code").GetString());
        Assert.Contains("EvidenceFormat.IsDigest", issue.GetProperty("method").GetString());
    }

    [Fact]
    public async Task RejectsAnInvertedBitInTheDomainModelDecoder()
    {
        string reviewed = CopyCompilerSources("Proofs", "Zephyr.ProofChecking");
        string candidate = FilePath("ModelRules.zcs");
        File.WriteAllText(candidate, File.ReadAllText(candidate).Replace("? 1 : -1;", "? -1 : 1;", StringComparison.Ordinal));
        Execution broken = await Run(1, "verify", FilePath("."), "--all", "--il", "--lock", reviewed, "--format", "agent");
        JsonElement failure = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2009", failure.GetProperty("code").GetString());
        Assert.Contains("ModelRules.Decode", failure.GetProperty("method").GetString());
        JsonElement witness = failure.GetProperty("counterexample");
        Assert.True((witness.GetProperty("$left").GetString(), witness.GetProperty("$right").GetString())
            is ("48", "1") or ("49", "-1"));
    }

    [Fact]
    public async Task RejectsAnInitializerReaderWithReversedByteOrder()
    {
        string reviewed = CopyVerifierSources();
        string candidate = FilePath("OperandReader.zcs");
        File.WriteAllText(candidate, File.ReadAllText(candidate).Replace("BinaryPrimitives.ReadUInt16LittleEndian(bytes)",
            "BinaryPrimitives.ReadUInt16BigEndian(bytes)", StringComparison.Ordinal));

        Execution broken = await Run(1, "verify", FilePath("."), "--all", "--lock", reviewed, "--format", "agent");
        JsonElement failure = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", failure.GetProperty("code").GetString());
        Assert.Contains("OperandReader.ReadElement", failure.GetProperty("method").GetString());
        JsonElement example = failure.GetProperty("counterexample");
        Assert.Equal("2", example.GetProperty("bytes.Length").GetString());
        Assert.NotEqual(example.GetProperty("bytes[0]").GetString(), example.GetProperty("bytes[1]").GetString());
    }

    [Fact]
    public async Task RejectsOverlappingBytePositionsInTheNativeTableEncoder()
    {
        string reviewed = CopyVerifierSources();
        string candidate = FilePath("TableEncoding.zcs");
        File.WriteAllText(candidate, File.ReadAllText(candidate).Replace("bytes[i] << (8 * i)",
            "bytes[i] << (7 * i)", StringComparison.Ordinal));

        Execution broken = await Run(1, "verify", FilePath("."), "--all", "--lock", reviewed, "--format", "agent");
        JsonElement failure = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2009", failure.GetProperty("code").GetString());
        Assert.Contains("TableEncoding.Pack", failure.GetProperty("method").GetString());
        Assert.True(int.Parse(failure.GetProperty("counterexample").GetProperty("bytes.Length").GetString()!,
            System.Globalization.CultureInfo.InvariantCulture) > 1);
    }

    [Fact]
    public async Task RejectsLoadingEightBytesFromASevenByteTail()
    {
        string reviewed = CopyVerifierSources();
        string candidate = FilePath("TableEncoding.zcs");
        File.WriteAllText(candidate, File.ReadAllText(candidate).Replace("available >= 8", "available >= 7",
            StringComparison.Ordinal));

        Execution broken = await Run(1, "verify", FilePath("."), "--all", "--lock", reviewed, "--format", "agent");
        JsonElement failure = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", failure.GetProperty("code").GetString());
        Assert.Contains("TableEncoding.NextBlock", failure.GetProperty("method").GetString());
        JsonElement witness = failure.GetProperty("counterexample");
        Assert.Equal("8", witness.GetProperty("maximum").GetString());
        int length = int.Parse(witness.GetProperty("length").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        int offset = int.Parse(witness.GetProperty("offset").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(7, length - offset);
    }

    [Fact]
    public async Task ATargetWithEqualRankCannotBeAcceptedAsAForwardEdge()
    {
        string reviewed = CopyVerifierSources();
        string candidate = FilePath("ControlFlow.zcs");
        File.WriteAllText(candidate, File.ReadAllText(candidate).Replace("rank[target] <= current",
            "rank[target] < current", StringComparison.Ordinal));
        Execution broken = await Run(1, "verify", FilePath("."), "--all", "--lock", reviewed, "--format", "agent");
        JsonElement failure = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2009", failure.GetProperty("code").GetString());
        Assert.Contains("ControlFlow.Advances", failure.GetProperty("method").GetString());
        Assert.True(failure.GetProperty("counterexample").TryGetProperty("$index", out _));

        // Weakening the invariant as well just moves the failure to the
        // postcondition. Neither edit can justify a non-increasing edge.
        File.WriteAllText(candidate, File.ReadAllText(candidate).Replace("rank[t] > current",
            "rank[t] >= current", StringComparison.Ordinal));
        Execution weakened = await Run(1, "verify", FilePath("."), "--all", "--lock", reviewed, "--format", "agent");
        JsonElement rejected = Assert.Single(weakened.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", rejected.GetProperty("code").GetString());
        JsonElement example = rejected.GetProperty("counterexample");
        Assert.Equal("1", example.GetProperty("rank.Length").GetString());
        Assert.Equal("1", example.GetProperty("targets.Length").GetString());
        Assert.Equal(example.GetProperty("source").GetString(), example.GetProperty("targets[0]").GetString());
    }

    [Fact]
    public async Task RejectsAFifthGroupThatWouldDiscardAnOverflowingBit()
    {
        string reviewed = CopyCompilerSources("Proofs", "Zephyr.ProofChecking");
        string candidate = FilePath("ProofEncoding.zcs");
        File.WriteAllText(candidate, File.ReadAllText(candidate).Replace("input[4] > 15",
            "input[4] > 16", StringComparison.Ordinal));
        Execution broken = await Run(1, "verify", FilePath("."), "--all", "--lock", reviewed, "--format", "agent");
        JsonElement failure = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", failure.GetProperty("code").GetString());
        Assert.Contains("ProofEncoding.Read", failure.GetProperty("method").GetString());
        Assert.Equal("16", failure.GetProperty("counterexample").GetProperty("input[4]").GetString());
    }

    [Fact]
    public async Task RejectsAnInvertedChoiceBeforeTheGateWriterRuns()
    {
        string reviewed = CopyCompilerSources("Proofs", "Zephyr.ProofChecking");
        string candidate = FilePath("GateReduction.zcs");
        string original = File.ReadAllText(candidate);
        string[] arguments = ["verify", FilePath("."), "--all", "--il", "--lock", reviewed, "--format", "agent"];

        // If the alternatives are complements, using yes in place of
        // no inverts the result on every row of the truth table.
        File.WriteAllText(candidate, original.Replace("GateAction.Xor, condition, no",
            "GateAction.Xor, condition, yes", StringComparison.Ordinal));
        Execution choice = await Run(1, arguments);
        JsonElement failure = Assert.Single(choice.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", failure.GetProperty("code").GetString());
        Assert.Contains("GateReduction.Select", failure.GetProperty("method").GetString());
        JsonElement witness = failure.GetProperty("counterexample");
        Assert.Equal(-Value("yes"), Value("no"));
        Assert.True(Math.Abs(Value("condition")) > 1);

        // Dropping the swap makes the cache identify opposite choices.
        File.WriteAllText(candidate, original.Replace("(-condition, no, yes)", "(-condition, yes, no)",
            StringComparison.Ordinal));
        Execution ordering = await Run(1, arguments);
        failure = Assert.Single(ordering.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", failure.GetProperty("code").GetString());
        Assert.Contains("GateReduction.NormalizeSelect", failure.GetProperty("method").GetString());
        witness = failure.GetProperty("counterexample");
        Assert.True(Value("condition") < 0);
        Assert.NotEqual(Value("yes"), Value("no"));

        int Value(string name) => int.Parse(witness.GetProperty(name).GetString()!,
            System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task RejectsGateEditsAndChangesToTheTruthTables()
    {
        string reviewed = CopyCompilerSources("Proofs", "Zephyr.ProofChecking");
        string gate = FilePath("GateEncoding.zcs");
        string original = File.ReadAllText(gate);
        string[] arguments = ["verify", FilePath("."), "--lock", reviewed, "--all", "--il", "--format", "agent"];

        // A sign error in a consensus clause can rule out valid
        // assignments without making a single clause malformed.
        File.WriteAllText(gate, original.Replace("literals[14] = wires.Output;", "literals[14] = -wires.Output;", StringComparison.Ordinal));
        Execution wrongSign = await Run(1, arguments);
        JsonElement failure = Assert.Single(wrongSign.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", failure.GetProperty("code").GetString());
        Assert.Contains("GateEncoding.Select", failure.GetProperty("method").GetString());
        Assert.Equal("18", failure.GetProperty("counterexample").GetProperty("literals.Length").GetString());

        File.WriteAllText(gate, original.Replace("0xAAAA", "0x5555", StringComparison.Ordinal));
        Execution differentMeaning = await Run(1, arguments);
        Assert.Contains(differentMeaning.Json.GetProperty("diagnostics").EnumerateArray(),
            d => d.GetProperty("code").GetString() == "ZPH3001");
    }

    [Fact]
    public async Task RejectsWrongOpcodeChangedPromiseAndStaleAssembly()
    {
        string directory = Path.Combine(Root, "src", "Compilers", "Native", "Zephyr.Native", "Verified");
        string reviewed = Path.Combine(directory, "contracts.lock.json");
        string candidate = FilePath("BranchEncoding.zcs");
        string image = FilePath("candidate.dll");
        foreach (string source in Directory.GetFiles(directory, "*.zcs"))
        {
            File.Copy(source, FilePath(Path.GetFileName(source)));
        }

        string broken = File.ReadAllText(candidate).Replace("0x14000000u", "0x1C000000u", StringComparison.Ordinal);
        File.WriteAllText(candidate, broken);
        string[] inputs = [FilePath("."), "--all", "--il", "--json"];
        Execution body = await Run(1, ["verify", .. inputs, "--lock", reviewed]);
        Assert.Equal("ZPH2001", Failure(body));
        Assert.True(body.Json.GetProperty("diagnostics")[0].GetProperty("counterexample").TryGetProperty("delta", out _));

        File.WriteAllText(candidate, broken.Replace("result >> 26 == 5", "result >> 26 == 7", StringComparison.Ordinal));
        await Run(0, ["build", .. inputs, "-o", image]);
        Assert.Equal("ZPH3001", Failure(await Run(1, ["verify", .. inputs, "--lock", reviewed])));

        Execution stale = await Run(1, "verify", directory, "--all", "--il", "--lock", reviewed, "--binary", image, "--json");
        Assert.Equal("ZPH2001", Failure(stale));
        var method = Assert.Single(stale.Json.GetProperty("methods").EnumerateArray(), m => !m.GetProperty("verified").GetBoolean());
        Assert.Equal("cil", method.GetProperty("obligations").EnumerateArray().Last().GetProperty("layer").GetString());

        static string? Failure(Execution result) =>
            Assert.Single(result.Json.GetProperty("diagnostics").EnumerateArray()).GetProperty("code").GetString();
    }

    [Fact]
    public async Task ComparesAnUnalignedOperandStoreWithFourIndividualWrites()
    {
        // Like PatchX64, but leave the order of the four bytes unspecified.
        // Comparison must catch a byte swap even when both bodies verify.
        const string source = """
            using System;
            using System.Buffers.Binary;
            using Zephyr;
            static class Encoder
            {
                [Total, NoAlloc]
                internal static verified void Write(Span<byte> code, int site, int value)
                    requires site >= 0 && site <= code.Length - 4;
                    modifies code.Slice(site, 4);
                {
                    BinaryPrimitives.WriteInt32LittleEndian(code[site..], value);
                }
            }
            """;
        string original = FilePath("Original.zcs");
        string candidate = FilePath("Candidate.zcs");
        File.WriteAllText(original, source.Replace("BinaryPrimitives.WriteInt32LittleEndian(code[site..], value);", """
                code[site] = unchecked((byte)value);
                code[site + 1] = unchecked((byte)(value >> 8));
                code[site + 2] = unchecked((byte)(value >> 16));
                code[site + 3] = unchecked((byte)(value >> 24));
            """, StringComparison.Ordinal));
        File.WriteAllText(candidate, source);
        await Run(0, "compare", original, candidate, "--all");

        File.WriteAllText(candidate, source.Replace("LittleEndian", "BigEndian", StringComparison.Ordinal));
        await Run(0, "verify", candidate, "--all", "--il");
        Execution swapped = await Run(1, "compare", original, candidate, "--all", "--json");
        JsonElement error = Assert.Single(swapped.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH4002", error.GetProperty("code").GetString());
        JsonElement witness = error.GetProperty("counterexample");
        Assert.Equal("code", witness.GetProperty("$buffer").GetString());
        int site = int.Parse(witness.GetProperty("site").GetString()!);
        Assert.InRange(int.Parse(witness.GetProperty("$index").GetString()!), site, site + 3);
        Assert.NotEqual(witness.GetProperty("$sourceElement").GetString(), witness.GetProperty("$cilElement").GetString());
    }

    [Fact]
    public void WatchReplacementReturnsTheFirstUnassignedOrTrueLiteral()
    {
        int[] values = [0, -1, 1, 0];
        Assert.Equal(0, WatchRules.NextWatch([], values));
        Assert.Equal(2, WatchRules.NextWatch([1, -2], values));
        Assert.Equal(2, WatchRules.NextWatch([1, -2, -3, -1], values));
        Assert.Equal(1, WatchRules.NextWatch([1, 2, -3], values));
        Assert.Equal(1, WatchRules.NextWatch([1, int.MinValue, -3], values));
        Assert.Equal(2, WatchRules.Slot(1));
        Assert.Equal(3, WatchRules.Slot(-1));
        Assert.Equal(int.MaxValue, WatchRules.Slot(-1073741823));
    }
}
