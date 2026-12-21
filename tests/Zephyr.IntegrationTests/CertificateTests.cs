using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Zephyr.CommandLine;
using Zephyr.ProofChecking;
using Checker = Zephyr.ProofChecker.Program;

namespace Zephyr.IntegrationTests;

public sealed class CertificateTests : CliFixture
{
    [Fact]
    public async Task CertifiesBothMemoryOutcomesOfAnInlinedWriter()
    {
        string source = FilePath("Batch.zcs");
        File.WriteAllText(source, """
            using System;
            using Zephyr;
            static class Batch
            {
                [Total, NoAlloc]
                static verified void Assign(Span<int> slot, int value)
                    requires slot.Length > 0;
                    modifies slot[..1];
                    ensures slot[0] == (value < 0 ? 0 : value);
                {
                    if (value < 0)
                    {
                        slot[0] = 0;
                        return;
                    }
                    slot[0] = value;
                }

                [Total, NoAlloc]
                static verified int Publish(Span<int> output, int value)
                    requires output.Length >= 2;
                    modifies output[..2];
                    ensures result == (value < 0 ? 0 : value);
                    ensures output[0] == 7 && output[1] == result;
                {
                    Span<int> pair = stackalloc int[] { 7, 8 };
                    Assign(pair[1..], value);
                    pair.CopyTo(output);
                    return pair[1];
                }
            }
            """);
        string binary = FilePath("batch.o");
        string archive = FilePath("batch.proof.json");
        string certificate = FilePath("batch.rup.json");
        string[] options = [source, "--all", "--target", "linux-x64", "--evidence", archive, "--certificate", certificate];
        await Run(0, ["native", .. options, "-o", binary]);
        await Run(0, ["replay", .. options, "--binary", binary]);
        Assert.True(Standalone(0, archive, certificate, "--binary", binary).GetProperty("derivedClauses").GetInt32() > 0);
    }

    [Fact]
    public async Task ReplaysBothRunsAndTheCallersUseOfADependency()
    {
        string policy = Example("AgentTelemetry/Policy");
        string review = Example("AgentTelemetry/contracts.lock.json");
        string archive = FilePath("dashboard.json");
        string certificate = FilePath("dashboard.rup.json");
        string binary = FilePath("Dashboard.dll");
        string[] options = [policy, "--all", "--checked", "--lock", review, "--evidence", archive, "--certificate", certificate];
        await Run(0, ["build", .. options, "-o", binary]);
        await Run(0, ["replay", .. options, "--il", "--binary", binary]);
        Standalone(0, archive, certificate, "--binary", binary, "--lock", review);
        string text = File.ReadAllText(archive);
        Assert.Contains("ZPH2021", text);
        Assert.Contains("other.item.Tool", text);
        File.WriteAllText(archive, text.Replace("other.item.Tool", "program.item.Tool"));
        Standalone(1, archive, certificate, "--binary", binary, "--lock", review);
        await Run(1, ["replay", .. options, "--il", "--binary", binary]);
    }

    [Fact]
    public async Task ProgramSymbolsCannotBeCapturedByPrintedLetBindings()
    {
        string source = FilePath("Names.zcs");
        string archive = FilePath("names.json");
        string certificate = FilePath("names.rup.json");
        File.WriteAllText(source, """
            using System;
            using Zephyr;

            static class Names
            {
                [Total, Pure, NoAlloc]
                static verified bool Endpoints(ReadOnlySpan<byte> items, int a, int b)
                    requires a > 0 && b > 0;
                    ensures result == (items.Length > 0 && a == items[0] && b == items[^1]);
                    => items.Length > 0 && a == items[0] && b == items[^1];
            }
            """);
        string[] options = [source, "--all", "--il", "--checked", "--evidence", archive, "--certificate", certificate];
        await Run(0, ["verify", .. options]);
        await Run(0, ["replay", .. options]);
        Standalone(0, archive, certificate);
        Assert.DoesNotContain("(declare-fun a!", File.ReadAllText(archive));
    }

    [Fact]
    public async Task VerifiesLocalTableWritesWithAnEmptyCallerWriteSet()
    {
        string source = FilePath("Policy.zcs");
        string archive = FilePath("table.json");
        string certificate = FilePath("table.rup.json");
        File.WriteAllText(source, """
            static class Policy
            {
                static verified byte Read(int i, byte replacement)
                    requires i >= 0 && i < 4;
                    ensures result == (i == 0 ? 4 : i == 1 ? replacement : i == 2 ? 2 : 1);
                {
                    byte[] table = [4, replacement, 2, 1];
                    return table[i];
                }
            }
            """);
        string[] options = [source, "--all", "--il", "--evidence", archive, "--certificate", certificate];
        await Run(0, ["verify", .. options]);
        await Run(0, ["replay", .. options]);
        Standalone(0, archive, certificate);
    }

    [Fact]
    public async Task CertifiesAPairOfLargeViewsAtIndependentRuntimePositions()
    {
        string source = FilePath("Reconciliation.zcs");
        string archive = FilePath("reconciliation.json");
        string certificate = FilePath("reconciliation.rup.json");
        File.WriteAllText(source, """
            using System;
            using Zephyr;
            using static Zephyr.Contract;

            static class Reconciliation
            {
                [Total, Pure, NoAlloc]
                static verified bool Different(ReadOnlySpan<byte> pending, ReadOnlySpan<byte> done)
                    requires pending.Length >= 4096 && done.Length >= 4096;
                    requires ForAllPairs(pending, done, (x, y) => x != y);
                    ensures result;
                    => pending[^1] != done[^2];
            }
            """);
        string[] options = [source, "--all", "--checked", "--il", "--evidence", archive, "--certificate", certificate];
        await Run(0, ["verify", .. options]);
        JsonElement report = Standalone(0, archive, certificate);
        Assert.Equal(1, report.GetProperty("quantifiedDomains").GetInt32());
        await Run(0, ["replay", .. options]);
    }

    [Fact]
    public async Task ReplaysQuantifiedModelsAndChecksEveryAdditionalInstance()
    {
        string source = FilePath("Validation.zcs");
        string archive = FilePath("validation.json");
        string certificate = FilePath("validation.rup.json");
        File.WriteAllText(source, """
            using System;
            using Zephyr;
            using static Zephyr.Contract;

            static class Validation
            {
                [Total, Pure, NoAlloc]
                static verified int Score(ReadOnlySpan<int> scores)
                    requires scores.Length >= 4096;
                    requires ForAll(scores, score => score >= 0 && score <= 10);
                    ensures result >= 0 && result <= 10;
                    => scores[^1];

                static verified void Both(ReadOnlySpan<byte> data)
                    requires !ForAll(data, b => b != 77) && !ForAll(data, b => b != 33);
                { }

                static verified bool Same(ReadOnlySpan<byte> submitted, ReadOnlySpan<byte> approved)
                    requires submitted.Length >= 8 && submitted.SequenceEqual(approved);
                    ensures result;
                    => submitted[0] == approved[0];
            }
            """);
        string[] options = [source, "--all", "--checked", "--il", "--evidence", archive, "--certificate", certificate];
        await Run(0, ["verify", .. options]);
        byte[] initial = File.ReadAllBytes(certificate);
        Certificate proof = Certificate.Parse(initial);
        Assert.Equal(Certificate.ModelFormat, proof.Schema);
        Assert.Equal(3, proof.Proofs.Count(p => p.Model != null));
        Assert.Contains(proof.Proofs, p => p.Instances?.Any(h => h.Term != null) == true);
        JsonElement report = Standalone(0, archive, certificate);
        Assert.Equal(Certificate.ModelFormat, report.GetProperty("certificateSchema").GetString());
        Assert.Equal(3, report.GetProperty("domains").GetInt32());
        Assert.Equal(3, report.GetProperty("quantifiedDomains").GetInt32());
        Assert.True(report.GetProperty("additionalInstances").GetInt32() > 0);
        await Run(0, ["replay", .. options]);
        await Run(0, ["verify", .. options]);
        Assert.Equal(initial, File.ReadAllBytes(certificate));

        QueryProof first = proof.Proofs.First(p => p.Model != null);
        first.Steps![^1][^1] = int.MaxValue;
        File.WriteAllBytes(certificate, proof.Serialize());
        Standalone(1, archive, certificate);

        proof = Certificate.Parse(initial);
        QueryProof both = Assert.Single(proof.Proofs, p => p.Model?.Predicates.Length == 2);
        string[] positions = both.Model!.Predicates;
        Assert.NotEqual(positions[0], positions[1]);
        positions[0] = positions[1];
        File.WriteAllBytes(certificate, proof.Serialize());
        Standalone(1, archive, certificate);
        Assert.Contains("ZPH3008", (await Run(1, ["replay", .. options])).Output);

        proof = Certificate.Parse(initial);
        QueryProof instantiated = proof.Proofs.First(p => p.Instances != null);
        instantiated.Instances![0] = new Instance(0, Term: int.MaxValue);
        File.WriteAllBytes(certificate, proof.Serialize());
        Standalone(1, archive, certificate);
    }

    [Fact]
    public async Task PackedProofsUndergoTheSameResolutionChecksAsPlainSteps()
    {
        string source = FilePath("Budget.zcs");
        string archive = FilePath("budget.json");
        string certificate = FilePath("budget.rup.json");
        File.WriteAllText(source, """
            static class Policy
            {
                static verified int Limit(int value) ensures result >= 0; => value < 0 ? 0 : value;
            }
            """);
        string[] options = [source, "--all", "--il", "--evidence", archive, "--certificate", certificate];
        await Run(0, ["verify", .. options]);
        Certificate original = Certificate.Parse(File.ReadAllBytes(certificate));
        Assert.Equal(Certificate.Format, original.Schema);
        Certificate packed = original with { Schema = Certificate.PackedFormat };
        File.WriteAllBytes(certificate, packed.Serialize());
        Standalone(0, archive, certificate);
        await Run(0, ["replay", .. options]);

        QueryProof refutation = packed.Proofs.First(proof => proof.Steps != null);
        refutation.Steps![^1][^1] = int.MaxValue;
        File.WriteAllBytes(certificate, packed.Serialize());
        Assert.Contains("hint", Standalone(1, archive, certificate).GetProperty("error").GetString());
        Assert.Contains("ZPH3008", (await Run(1, ["replay", .. options])).Output);
    }

    [Fact]
    public async Task MalformedUnicodeProducesStructuredFailures()
    {
        string archive = FilePath("policy.proof.json");
        string certificate = FilePath("policy.rup.json");
        string[] options = [Example("AgentWorkflow/Repair.zcs"), "--evidence", archive, "--certificate", certificate, "--json"];
        await Run(0, ["verify", .. options]);
        byte[] intact = File.ReadAllBytes(certificate);
        foreach (string path in new[] { certificate, archive })
        {
            File.WriteAllText(path, """{"schema":"\ud800","evidenceSha256":"","proofs":[]}""");
            Assert.False(Standalone(1, archive, certificate).GetProperty("success").GetBoolean());
            Execution result = await Run(1, ["replay", .. options]);
            Assert.Equal("ZPH3008", result.Json.GetProperty("diagnostics")[0].GetProperty("code").GetString());
            File.WriteAllBytes(certificate, intact);
        }
    }

    [Theory]
    [InlineData("linux-x64")]
    [InlineData("linux-arm64")]
    [InlineData("osx-arm64")]
    public async Task IndependentlyChecksAllLayersAndPinsTheArtifact(string target)
    {
        string archive = FilePath("policy.proof.json");
        string certificate = FilePath("policy.rup.json");
        string binary = FilePath("policy.o");
        string[] args = [Example("AgentWorkflow/Baseline.zcs"), "--all", "--target", target,
            "--lock", Example("AgentWorkflow/contracts.lock.json"), "--evidence", archive, "--certificate", certificate];
        await Run(0, ["native", .. args, "-o", binary]);
        byte[] first = File.ReadAllBytes(certificate);
        string expected = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(archive)));
        string[] check = [archive, certificate, "--binary", binary, "--lock", Example("AgentWorkflow/contracts.lock.json"), "--expect", expected];
        JsonElement report = Standalone(0, check);
        Assert.True(report.GetProperty("derivedClauses").GetInt32() > 0);
        Assert.Equal(1, report.GetProperty("domains").GetInt32());
        Assert.Equal(expected, report.GetProperty("evidenceSha256").GetString());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(binary))),
            report.GetProperty("binarySha256").GetString());
        await Run(0, ["replay", .. args, "--binary", binary]);
        await Run(0, ["native", .. args, "-o", binary]);
        Assert.Equal(first, File.ReadAllBytes(certificate));
        Standalone(1, archive, certificate);
        Standalone(1, archive, certificate, "--binary", binary);
        Standalone(1, archive, certificate, "--binary", binary, "--lock", Example("AgentLemmas/contracts.lock.json"));
        Standalone(1, [.. check[..^1], new string('0', 64)]);
        File.AppendAllText(binary, "changed");
        Standalone(1, check);
    }

    [Fact]
    public async Task ReplaysASearchWithADifferentKeyForEachElement()
    {
        string source = FilePath("Keys.zcs");
        string archive = FilePath("keys.json");
        string certificate = FilePath("keys.rup.json");
        File.WriteAllText(source, """
            using System;
            using Zephyr;
            using static Zephyr.Contract;
            public static class Keys
            {
                static verified bool Each(int[] data)
                    requires data != null;
                    ensures ForAll(data, value => data.AsSpan().Contains(value));
                    ensures ForAll(data, (i, value) => data.AsSpan().IndexOf(value) <= i);
                    => true;
            }
            """);
        string[] options = [source, "--all", "--il", "--checked", "--evidence", archive, "--certificate", certificate];
        await Run(0, ["verify", .. options]);
        await Run(0, ["replay", .. options]);
        Standalone(0, archive, certificate);
    }

    [Theory]
    [InlineData("linux-arm64")]
    [InlineData("linux-x64")]
    public async Task ChecksSearchPositionsUsedToComputeALaterAddress(string target)
    {
        string source = FilePath("Fields.zcs");
        string archive = FilePath("fields.json");
        string certificate = FilePath("fields.rup.json");
        string binary = FilePath("fields.o");
        string bindings = FilePath("Fields.g.cs");
        File.WriteAllText(source, """
            using System;
            using Zephyr;
            public static class Fields
            {
                [Total, Pure, NoAlloc]
                static verified int Split(ReadOnlySpan<byte> line)
                    requires line.IndexOf((byte)'=') >= 0;
                    ensures result >= -1;
                    => line[(line.IndexOf((byte)'=') + 1)..].IndexOfAny((byte)9, (byte)32);
            }
            """);
        string[] options = [source, "--all", "--target", target, "--checked",
            "--evidence", archive, "--certificate", certificate, "--bindings", bindings];
        await Run(0, ["native", .. options, "-o", binary]);
        await Run(0, ["replay", .. options, "--binary", binary]);
        JsonElement report = Standalone(0, archive, certificate, "--binary", binary, "--bindings", bindings);
        Assert.True(report.GetProperty("quantifiedDomains").GetInt32() > 0);
        Assert.Contains("The decoded counter recovers the search position", File.ReadAllText(archive));
    }

    [Fact]
    public async Task BindsAStatefulGateToItsReviewedLockAndGeneratedInterop()
    {
        string archive = FilePath("claim.proof.json");
        string certificate = FilePath("claim.rup.json");
        string binary = FilePath("claim.o");
        string bindings = FilePath("claim.g.cs");
        string review = Example("AgentCertificates/contracts.lock.json");
        string[] options = [Example("AgentCertificates/Policy"), "--all", "--target", "linux-x64",
            "--lock", review, "--evidence", archive, "--certificate", certificate, "--bindings", bindings];
        await Run(0, ["native", .. options, "-o", binary]);
        string[] check = [archive, certificate, "--binary", binary, "--lock", review];
        Standalone(1, check);
        JsonElement report = Standalone(0, [.. check, "--bindings", bindings]);
        Assert.True(report.GetProperty("obligations").GetInt32() > 100);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(bindings))),
            report.GetProperty("bindingsSha256").GetString());
        await Run(0, ["replay", .. options, "--binary", binary]);
        File.AppendAllText(bindings, "\n");
        Standalone(1, [.. check, "--bindings", bindings]);
        await Run(1, ["replay", .. options, "--binary", binary]);
    }

    [Fact]
    public async Task RejectsChangedInputWitnessesTraceStepsAndArchives()
    {
        string archive = FilePath("policy.proof.json");
        string certificate = FilePath("policy.rup.json");
        string[] args = [Example("AgentWorkflow/Repair.zcs"), "--all", "--il", "--evidence", archive, "--certificate", certificate];
        await Run(0, ["verify", .. args]);
        Standalone(0, archive, certificate);
        byte[] intact = File.ReadAllBytes(certificate);
        JsonNode proof = JsonNode.Parse(intact)!;
        JsonArray queries = proof["proofs"]!.AsArray();
        queries[0]!["assignment"] = new string('0', queries[0]!["assignment"]!.GetValue<string>().Length);
        File.WriteAllText(certificate, proof.ToJsonString());
        Standalone(1, archive, certificate);
        Execution altered = await Run(1, ["replay", .. args, "--json"]);
        Assert.Equal("ZPH3008", altered.Json.GetProperty("diagnostics")[0].GetProperty("code").GetString());

        proof = JsonNode.Parse(intact)!;
        proof["proofs"]![1]!["steps"]![0]![0] = int.MinValue;
        File.WriteAllText(certificate, proof.ToJsonString());
        Standalone(1, archive, certificate);

        proof = JsonNode.Parse(intact)!;
        proof["proofs"]!.AsArray().RemoveAt(1);
        File.WriteAllText(certificate, proof.ToJsonString());
        Standalone(1, archive, certificate);
        File.WriteAllBytes(certificate, intact);
        File.AppendAllText(archive, "\n");
        Standalone(1, archive, certificate);
        await Run(1, ["replay", .. args]);
    }

    [Fact]
    public async Task RequiresMatchingEvidenceAndRejectsIneligibleBuildsBeforeWriting()
    {
        string archive = FilePath("budget.json");
        string certificate = FilePath("budget.rup.json");
        string binary = FilePath("budget.dll");
        string source = Example("AgentWorkflow/Baseline.zcs");
        await Run(2, "verify", source, "--certificate", certificate);
        await Run(2, "verify", source, "--certificate", archive, "--evidence", archive);
        await Run(2, "build", source, "--certificate", binary, "--evidence", archive, "-o", binary);

        string[] options = ["--certificate", certificate, "--evidence", archive];
        await Run(0, ["build", source, .. options, "-o", binary]);
        Standalone(0, archive, certificate, "--binary", binary);
        await Run(0, ["replay", source, .. options, "--binary", binary]);
        string[] paths = [binary, archive, certificate];
        byte[][] saved = paths.Select(File.ReadAllBytes).ToArray();
        string unsupported = FilePath("Unsupported.zcs");
        File.WriteAllText(unsupported, """
            using static Zephyr.Contract;
            static class A
            {
                static verified void RequiresEach(int[] input)
                    requires input != null;
                    requires ForAll(0, input.Length, i => ForAll(0, input.Length, j => i != j || input[i] > 0));
                { }
            }
            """);
        await Run(0, "verify", unsupported, "--il");
        Execution result = await Run(1, ["build", unsupported, .. options, "-o", binary, "--json"]);
        Assert.Equal("ZPH3008", result.Json.GetProperty("diagnostics")[0].GetProperty("code").GetString());
        for (int i = 0; i < paths.Length; i++)
        {
            Assert.Equal(saved[i], File.ReadAllBytes(paths[i]));
        }
    }

    [Fact]
    public void ProofSearchAgreesWithAnExhaustiveOracleAndTheIndependentChecker()
    {
        var random = new Random(4087);
        for (int run = 0; run < 600; run++)
        {
            int n = random.Next(1, 9);
            var circuit = new BooleanCircuit(default);
            int[] variables = [.. Enumerable.Range(0, n).Select(_ => circuit.Variable())];
            var clauses = new List<int[]>();
            int count = random.Next(1, 8 * n + 1);
            for (int i = 0; i < count; i++)
            {
                int[] row = [.. Enumerable.Range(0, random.Next(1, 5)).Select(_ =>
                    variables[random.Next(n)] * (random.Next(2) == 0 ? 1 : -1))];
                clauses.Add(row);
                circuit.Assert(row.Aggregate(BooleanCircuit.False, circuit.Or));
            }

            bool expected = Enumerable.Range(0, 1 << n).Any(bits =>
                clauses.All(row => row.Any(x => ((bits & (1 << (Math.Abs(x) - 2))) != 0) == (x > 0))));
            QueryProof proof = new ProofSearch(circuit.VariableCount, 5_000, default).Solve(circuit);
            Assert.Equal(expected, proof.Assignment != null);
            ResolutionChecker.Check(circuit, expected, proof);
        }
    }

    [Fact]
    public void CancellationDoesNotIssueAnAnswer()
    {
        var token = new CancellationToken(true);
        var circuit = new BooleanCircuit(token);
        var search = new ProofSearch(circuit.VariableCount, 5_000, token);
        Assert.Throws<OperationCanceledException>(() => search.Solve(circuit));
        Assert.Equal(130, Checker.Run(["file", "cert"], TextWriter.Null, TextWriter.Null, token));
    }
}
