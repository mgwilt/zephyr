using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Zephyr.CommandLine;

namespace Zephyr.IntegrationTests;

public sealed class WatchTests : CliFixture
{
    [Theory]
    [InlineData("json", "zephyr.verification/v1")]
    [InlineData("agent", "zephyr.agent/v1")]
    public async Task ReportsInputLossAndRecoversEvenWhenRestoredContentIsIdentical(string format, string schema)
    {
        string source = FilePath("test.zcs");
        string report = FilePath("result.json");
        string baseline = FilePath("lock.json");
        const string Code = "static class C { static verified int Get() ensures result == 42; => 42; }";
        File.WriteAllText(source, Code);
        await Run(0, "lock", source, "-o", baseline);
        string review = File.ReadAllText(baseline);
        using var output = new JsonLines();
        using var error = new StringWriter();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Task<int> watch = Program.RunAsync(["watch", source, "--format", format, "--report", report, "--lock", baseline],
            output, error, stop.Token);

        async Task Expect(string? diagnostic = null)
        {
            JsonElement result = await output.ReceiveAsync(stop.Token);
            Assert.Equal(schema, result.GetProperty("schema").GetString());
            Assert.Equal(diagnostic == null, result.GetProperty("success").GetBoolean());
            Assert.Equal(diagnostic == null, JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(report))
                .GetProperty("success").GetBoolean());
            if (diagnostic != null)
            {
                Assert.Equal(diagnostic, result.GetProperty("diagnostics")[0].GetProperty("code").GetString());
            }
        }

        try
        {
            await Expect();
            File.Move(source, source + ".bak");
            await Expect("ZPH1000");
            File.Move(source + ".bak", source);
            await Expect();
            File.WriteAllText(baseline, "{");
            await Expect("ZPH3001");
            File.WriteAllText(baseline, review);
            await Expect();
            File.Move(baseline, baseline + ".bak");
            await Expect("ZPH3001");
            File.Move(baseline + ".bak", baseline);
            await Expect();
            File.WriteAllText(source, Code.Replace("=> 42", "=> 41"));
            await Expect("ZPH2001");
            File.WriteAllText(source, Code);
            await Expect();
        }
        finally
        {
            stop.Cancel();
            Assert.Equal(130, await watch);
        }

        Assert.Empty(error.ToString());
    }

    [Fact]
    public async Task RebuildsJustTheChangedManagedProofAndKeepsTheLastVerifiedOutput()
    {
        const string Code = """
            public static class Plan
            {
                public static verified int Debit(int n) requires n > 0; ensures result == n - 1; => n - 1;
                public static verified int Reserve(int x) requires x > 0; ensures result == x - 1; => Debit(x);
            }
            """;
        string source = FilePath("plan.zcs");
        string binary = FilePath("Plan.dll");
        string contract = FilePath("plan.lock.json");
        Replace(source, Code);
        await Run(0, "lock", source, "-o", contract);
        await ObserveAsync([source, "-o", binary, "--lock", contract, "--export"], async receive =>
        {
            JsonElement original = await receive();
            Assert.Equal("csharp+cil", original.GetProperty("target").GetString());
            Assert.Equal(binary, original.GetProperty("artifact").GetString());
            byte[] first = File.ReadAllBytes(binary);
            string companion = File.ReadAllText(binary + ".zephyr.json");

            async Task<JsonElement> EditAsync(string replacement)
            {
                Replace(source, replacement);
                JsonElement report = await receive();
                // Windows can briefly lock the replacement during the rename.
                // Watch reports the input error before checking the saved edit.
                JsonElement diagnostics = report.GetProperty("diagnostics");
                if (diagnostics.GetArrayLength() == 1 && diagnostics[0].GetProperty("code").GetString() == "ZPH1000")
                {
                    Assert.False(report.GetProperty("success").GetBoolean());
                    Assert.False(report.TryGetProperty("artifact", out _));
                    Assert.False(report.TryGetProperty("export", out _));
                    return await receive();
                }

                return report;
            }

            JsonElement rejected = await EditAsync(Code.Replace("=> n - 1", "=> n"));
            Assert.False(rejected.GetProperty("success").GetBoolean());
            Assert.Contains(rejected.GetProperty("diagnostics").EnumerateArray(), d => d.GetProperty("code").GetString() == "ZPH2001");
            Assert.Equal(first, File.ReadAllBytes(binary));
            Assert.Equal(companion, File.ReadAllText(binary + ".zephyr.json"));

            JsonElement drift = await EditAsync(Code.Replace("requires n > 0;", ""));
            Assert.Contains(drift.GetProperty("diagnostics").EnumerateArray(), d => d.GetProperty("code").GetString() == "ZPH3001");
            Assert.Equal(first, File.ReadAllBytes(binary));
            Assert.Equal(companion, File.ReadAllText(binary + ".zephyr.json"));

            JsonElement repaired = await EditAsync(Code.Replace("=> n - 1", "=> checked(n - 1)"));
            Assert.True(repaired.GetProperty("success").GetBoolean());
            Assert.Equal(1, repaired.GetProperty("statistics").GetProperty("reused").GetInt32());
            Assert.False(first.SequenceEqual(File.ReadAllBytes(binary)));
            Assert.NotEqual(companion, File.ReadAllText(binary + ".zephyr.json"));
            await Run(0, "verify", source, "--il", "--binary", binary, "--lock", contract);
        });
    }

    [Fact]
    public async Task ObservesBothLibraryInputsWithoutEditingTheCaller()
    {
        string policy = Example("AgentLibraries/Policy/ToolBudget.zcs");
        string runner = Example("AgentLibraries/Runner/Reservations.zcs");
        string library = FilePath("AgentPolicy.dll");
        string companion = library + ".zephyr.json";
        await Run(0, "build", policy, "--export", "-o", library);
        await ObserveAsync([runner, "--library", library], async receive =>
        {
            JsonElement before = await receive();
            Assert.True(before.GetProperty("success").GetBoolean());
            string digest = before.GetProperty("libraries")[0].GetProperty("bundleSha256").GetString()!;
            byte[] image = File.ReadAllBytes(library);
            byte[] damaged = (byte[])image.Clone();
            damaged[^1] ^= 1;
            Replace(library, damaged);
            Assert.Equal("ZPH1013", (await receive()).GetProperty("diagnostics")[0].GetProperty("code").GetString());
            Replace(library, image);
            Assert.True((await receive()).GetProperty("success").GetBoolean());

            string original = File.ReadAllText(companion);
            Replace(companion, "{");
            Assert.Equal("ZPH1013", (await receive()).GetProperty("diagnostics")[0].GetProperty("code").GetString());
            Replace(companion, original + " ");
            JsonElement updated = await receive();
            Assert.True(updated.GetProperty("success").GetBoolean());
            Assert.NotEqual(digest, updated.GetProperty("libraries")[0].GetProperty("bundleSha256").GetString());
            Assert.Equal(0, updated.GetProperty("statistics").GetProperty("reused").GetInt32());
        });
    }

    [Fact]
    public async Task BindsTheArchiveToTheWatchedAssembly()
    {
        string source = Example("AgentWorkflow/Baseline.zcs");
        string binary = FilePath("Budget.dll");
        string archive = FilePath("budget.json");
        await ObserveAsync([source, "-o", binary, "--evidence", archive], async receive =>
        {
            Assert.True((await receive()).GetProperty("success").GetBoolean());
            await Run(0, "replay", source, "--binary", binary, "--evidence", archive, "--il");
        });
    }

    [Theory]
    [InlineData("linux-arm64", false)]
    [InlineData("linux-x64", true)]
    public async Task CanEmitNativeArtifacts(string target, bool executable)
    {
        string source = Example(executable ? "AgentLabel" : "ServiceKernels/Inventory.zcs");
        string binary = FilePath(executable ? "policy.elf" : "policy.o");
        string[] args = executable ? [source, "--target", target, "--exe"] : [source, "--target", target];
        await ObserveAsync([.. args, "-o", binary], async receive =>
        {
            Assert.True((await receive()).GetProperty("success").GetBoolean());
            Assert.Equal(!executable, File.Exists(Path.ChangeExtension(binary, ".h")));
            await Run(0, ["verify", .. args, "--binary", binary]);
        });
    }

    [Fact]
    public async Task RebuildsExpandedNativeCallersWithoutRecheckingUnrelatedFunctions()
    {
        const string Code = """
            using Zephyr;
            public static class Tags
            {
                [Total, NoAlloc]
                static verified int Label(int x) ensures result > 0; => x == 0 ? 1 : 2;
                static verified int Select(int x) ensures result > 0; => Label(x);
                static verified bool Enabled(int x) => x > 0;
            }
            """;
        string source = FilePath("select.zcs");
        string binary = FilePath("select.o");
        Replace(source, Code);
        await ObserveAsync([source, "--target", "linux-x64", "-o", binary], async receive =>
        {
            Assert.True((await receive()).GetProperty("success").GetBoolean());
            byte[] first = File.ReadAllBytes(binary);
            Replace(source, Code.Replace("1 : 2", "1 : 0"));
            Assert.False((await receive()).GetProperty("success").GetBoolean());
            Assert.Equal(first, File.ReadAllBytes(binary));
            Replace(source, Code.Replace("1 : 2", "1 : 3"));
            JsonElement changed = await receive();
            Assert.True(changed.GetProperty("success").GetBoolean());
            Assert.Equal(1, changed.GetProperty("statistics").GetProperty("reused").GetInt32());
            Assert.False(first.SequenceEqual(File.ReadAllBytes(binary)));
            await Run(0, "verify", source, "--target", "linux-x64", "--binary", binary);
        });
    }

    [Fact]
    public async Task ValidatesAllBuildDestinationsBeforeWatching()
    {
        string source = Example("AgentWorkflow/Baseline.zcs");
        await Run(2, "watch", source, "-o", FilePath("file.zcs"));
        await Run(2, "watch", source, "-o", FilePath("Zephyr.Contracts.dll"));
        await Run(2, "watch", source, "--target", "linux-arm64", "-o", FilePath("fake.dll"));
        await Run(2, "watch", source, "--target", "linux-x64", "-o", FilePath("file.o"), "--report", FilePath("file.h"));
    }

    private static void Replace(string path, string content) => Replace(path, System.Text.Encoding.UTF8.GetBytes(content));

    private static void Replace(string path, byte[] content)
    {
        File.WriteAllBytes(path + ".new", content);
        File.Move(path + ".new", path, overwrite: true);
    }

    private static async Task ObserveAsync(string[] arguments, Func<Func<Task<JsonElement>>, Task> inspect)
    {
        using var output = new JsonLines();
        using var error = new StringWriter();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task<int> watch = Program.RunAsync(["watch", .. arguments, "--json"], output, error, stop.Token);
        try
        {
            await inspect(() => output.ReceiveAsync(stop.Token));
        }
        finally
        {
            stop.Cancel();
            Assert.True(await watch == 130, error.ToString());
        }

        Assert.Empty(error.ToString());
    }

    private sealed class JsonLines : StringWriter
    {
        private readonly Channel<string> _messages = Channel.CreateUnbounded<string>();

        public override void WriteLine(string? value) => _messages.Writer.TryWrite(value!);

        public async Task<JsonElement> ReceiveAsync(CancellationToken token) =>
            JsonSerializer.Deserialize<JsonElement>(await _messages.Reader.ReadAsync(token));
    }
}
