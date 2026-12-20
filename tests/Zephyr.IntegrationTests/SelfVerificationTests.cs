using System;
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
        string[] directories = Directory.GetDirectories(Path.Combine(Root, "src", "Compilers"), "Verified", SearchOption.AllDirectories);
        Assert.Contains(directories, path => Path.GetFileName(Path.GetDirectoryName(path)) == "Zephyr.ProofChecking");
        foreach (string directory in directories)
        {
            string project = Directory.GetParent(directory)!.Name;
            string assembly = project == "Zephyr.CommandLine" ? "zephyr" : project;
            JsonElement reviewed = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(directory, "contracts.lock.json")));
            JsonElement report = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(reports, assembly + ".json")));
            Assert.True(report.GetProperty("success").GetBoolean());
            Assert.Equal("csharp+cil", report.GetProperty("target").GetString());
            var contracts = reviewed.GetProperty("methods").EnumerateArray().ToDictionary(
                entry => entry.GetProperty("method").GetString()!, entry => entry.GetProperty("contractHash").GetString());
            Assert.NotEmpty(contracts);
            foreach (JsonElement method in report.GetProperty("methods").EnumerateArray())
            {
                Assert.True(contracts.Remove(method.GetProperty("method").GetString()!, out string? contract));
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
