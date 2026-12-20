using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Zephyr.Mcp;

namespace Zephyr.IntegrationTests;

public sealed class McpTests : CliFixture
{
    [Fact]
    public async Task AgentReviewsLocksRepairsAndComparesOverStdio()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        CancellationToken token = timeout.Token;
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "zephyr-test",
            Command = "dotnet",
            Arguments = [typeof(Program).Assembly.Location]
        });
        await using McpClient client = await McpClient.CreateAsync(transport, cancellationToken: token);
        IList<McpClientTool> tools = await client.ListToolsAsync(cancellationToken: token);
        Assert.Equal(new[] { "zephyr_compare", "zephyr_contracts", "zephyr_explain", "zephyr_refine", "zephyr_verify" },
            tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.All(tools, tool => Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint));

        static object[] Sources(string name) =>
            [new { path = "budget.zcs", text = File.ReadAllText(Example($"AgentWorkflow/{name}.zcs")) }];
        async Task<JsonElement> Call(string tool, Dictionary<string, object?> arguments)
        {
            CallToolResult response = await client.CallToolAsync(tool, arguments, cancellationToken: token);
            var text = Assert.IsType<TextContentBlock>(Assert.Single(response.Content));
            Assert.False(response.IsError, text.Text);
            Assert.Equal(text.Text, response.StructuredContent?.GetRawText());
            return response.StructuredContent!.Value;
        }

        JsonElement review = await Call("zephyr_contracts", new() { ["sources"] = Sources("Baseline") });
        JsonElement baseline = review.GetProperty("contractLock");
        Assert.Equal("zephyr.contracts/v1", baseline.GetProperty("schema").GetString());
        foreach ((string name, string code) in new[] { ("Regression", "ZPH2001"), ("Weakened", "ZPH3001") })
        {
            JsonElement failure = await Call("zephyr_verify", new() { ["sources"] = Sources(name), ["contractLock"] = baseline });
            Assert.False(failure.GetProperty("success").GetBoolean());
            Assert.Equal(code, failure.GetProperty("diagnostics")[0].GetProperty("code").GetString());
            if (code == "ZPH3001")
            {
                JsonElement edit = failure.GetProperty("diagnostics")[0].GetProperty("contractChange");
                Assert.Equal("clauses", edit.GetProperty("kind").GetString());
                Assert.Equal(2, edit.GetProperty("removed").GetArrayLength());
                Assert.Empty(edit.GetProperty("added").EnumerateArray());
            }
            JsonElement help = await Call("zephyr_explain", new() { ["code"] = code });
            Assert.False(string.IsNullOrEmpty(help.GetProperty("explanation").GetString()));
        }

        JsonElement repair = await Call("zephyr_verify", new()
        {
            ["sources"] = Sources("Repair"),
            ["contractLock"] = baseline,
            ["checkIl"] = true
        });
        Assert.True(repair.GetProperty("success").GetBoolean());
        Assert.Equal("csharp+cil", repair.GetProperty("target").GetString());
        JsonElement comparison = await Call("zephyr_compare", new()
        {
            ["baseline"] = Sources("Baseline"),
            ["candidate"] = Sources("Repair"),
            ["contractLock"] = baseline,
            ["includeObligations"] = true
        });
        Assert.True(comparison.GetProperty("success").GetBoolean());
        Assert.Contains(comparison.GetProperty("methods")[0].GetProperty("checks").EnumerateArray(),
            c => c.GetProperty("layer").GetString() == "comparison");

        JsonElement checkedResult = await Call("zephyr_verify", new()
        {
            ["sources"] = new[] { new { path = "Add.zcs", text = "class A { static verified int Add(int x) => x + 1; }" } },
            ["checkedArithmetic"] = true
        });
        Assert.False(checkedResult.GetProperty("success").GetBoolean());
        Assert.Equal("ZPH2003", checkedResult.GetProperty("diagnostics")[0].GetProperty("code").GetString());
        Assert.Equal(1, checkedResult.GetProperty("statistics").GetProperty("errors").GetInt32());

        JsonElement refinement = await Call("zephyr_refine", new()
        {
            ["baseline"] = Sources("Baseline"),
            ["candidate"] = Sources("Weakened"),
            ["contractLock"] = baseline,
            ["includeObligations"] = true,
            ["checkIl"] = true
        });
        Assert.False(refinement.GetProperty("success").GetBoolean());
        Assert.Equal("ZPH3004", refinement.GetProperty("diagnostics")[0].GetProperty("code").GetString());
        JsonElement methodReview = refinement.GetProperty("methods")[0];
        Assert.Equal("clauses", methodReview.GetProperty("reviewedChange").GetProperty("kind").GetString());
        Assert.Contains(methodReview.GetProperty("checks").EnumerateArray(), c =>
            c.GetProperty("layer").GetString() == "refinement");

        foreach (string architecture in new[] { "arm64", "x64" })
        {
            JsonElement native = await Call("zephyr_verify", new()
            {
                ["sources"] = Sources("Repair"),
                ["contractLock"] = baseline,
                ["nativeTarget"] = "linux-" + architecture,
                ["includeObligations"] = true
            });
            Assert.True(native.GetProperty("success").GetBoolean());
            Assert.Equal("csharp+cil+" + architecture, native.GetProperty("target").GetString());
            JsonElement method = native.GetProperty("methods")[0];
            Assert.Equal(method.GetProperty(architecture + "Sha256").GetString(),
                native.GetProperty("nativeSymbols")[0].GetProperty("sha256").GetString());
            Assert.Equal(64, method.GetProperty("cilSha256").GetString()!.Length);
            Assert.Equal(64, method.GetProperty("guardSha256").GetString()!.Length);
            JsonElement checks = method.GetProperty("checks");
            Assert.Contains(checks.EnumerateArray(), c => c.GetProperty("layer").GetString() == "guard");
            Assert.Equal(method.GetProperty("obligations").GetInt32(), checks.GetArrayLength());
            Assert.Contains(checks.EnumerateArray(), c => c.GetProperty("layer").GetString() == architecture);
            Execution cli = await Run(0, "verify", Example("AgentWorkflow/Repair.zcs"), "--target", "linux-" + architecture, "--json");
            Assert.Equal(cli.Json.GetProperty("nativeObjectSha256").GetString(), native.GetProperty("nativeObjectSha256").GetString());
        }

        JsonElement rejected = await Call("zephyr_verify", new()
        {
            ["sources"] = Sources("Weakened"),
            ["contractLock"] = baseline,
            ["nativeTarget"] = "linux-arm64"
        });
        Assert.False(rejected.GetProperty("success").GetBoolean());
        Assert.False(rejected.TryGetProperty("nativeObjectSha256", out _));
        Assert.False(rejected.TryGetProperty("nativeSymbols", out _));
    }

    [Fact]
    public async Task RejectsUnknownNativeTargetsAndAmbiguousLocks()
    {
        using var tools = new VerificationTools();
        VirtualSource[] inputs = [new VirtualSource("test.zcs", "class C { static verified int F() => 0; }")];
        CallToolResult invalid = await tools.VerifyAsync(inputs, default, nativeTarget: "linux-riscv64");
        Assert.True(invalid.IsError);
        string contents = File.ReadAllText(Example("AgentWorkflow/contracts.lock.json"));
        JsonElement mixed = JsonSerializer.Deserialize<JsonElement>(contents.Replace("\"methods\"", "\"Methods\"", StringComparison.Ordinal));
        Assert.True((await tools.VerifyAsync(inputs, default, contractLock: mixed)).IsError);
        Assert.True((await tools.CompareAsync(inputs, inputs, default, contractLock: mixed)).IsError);
        Assert.True((await tools.RefineAsync(inputs, inputs, default, contractLock: mixed)).IsError);
    }

    [Theory]
    [InlineData("/tmp/test.cs")]
    [InlineData("../other.cs")]
    [InlineData("C:\\directory\\name.cs")]
    [InlineData("https://example.com/code.cs")]
    [InlineData("ordinary.txt")]
    public async Task DocumentNamesAreVirtualAndRelative(string path)
    {
        using var tools = new VerificationTools();
        CallToolResult response = await tools.VerifyAsync([new VirtualSource(path, "class C { }")], default);
        Assert.True(response.IsError);
        Assert.Contains("relative", response.StructuredContent!.Value.GetProperty("error").GetString());
    }

    [Fact]
    public async Task HonorsRequestCancellation()
    {
        using var tools = new VerificationTools();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tools.VerifyAsync(
            [new VirtualSource("test.zcs", "")], new CancellationToken(true)));
    }
}
