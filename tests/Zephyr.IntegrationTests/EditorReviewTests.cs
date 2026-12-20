using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Zephyr.IntegrationTests;

public sealed class EditorReviewTests : CliFixture
{
    private const string Policy = "file:///work/Allowance.zcs";
    private const string Baseline = "static class A { public static verified int Cost(int n) ensures result == n; => n; }";

    [Fact]
    public async Task RefinedLocalDiagnosticsKeepTheExpressionAndTheInvalidAssignmentLinked()
    {
        const string Text = "static class A { static verified void F() { refined int n = 0 where n >= 0; n++; } }";
        using var client = new EditorConnection();
        await client.Initialize(new { checkIl = true });
        await client.Open(Policy, Text);
        Assert.Empty((await client.Diagnostics(Policy, 1)).EnumerateArray());
        Assert.Contains("runtime local", await client.Hover(Policy, Text.IndexOf("refined", StringComparison.Ordinal)));
        Assert.Contains("loop iterations", await client.Hover(Policy, Text.IndexOf("where", StringComparison.Ordinal)));
        await client.Review(Policy, 1, "pin");
        Assert.Empty((await client.Diagnostics(Policy, 1)).EnumerateArray());
        await client.Edit(Policy, 2, Text.Replace("n++", "n--"));
        JsonElement error = Assert.Single((await client.Diagnostics(Policy, 2)).EnumerateArray());
        Assert.Equal("ZPH2019", error.GetProperty("code").GetString());
        Assert.Equal("-1", error.GetProperty("data").GetProperty("counterexample").GetProperty("$local.n").GetString());
        Assert.Equal(Text.IndexOf("n++", StringComparison.Ordinal), Start(error));
        Assert.Equal(Text.IndexOf("n >=", StringComparison.Ordinal), Start(error.GetProperty("relatedInformation")[0].GetProperty("location")));
        await client.Shutdown();

        static int Start(JsonElement item) => item.GetProperty("range").GetProperty("start").GetProperty("character").GetInt32();
    }

    [Fact]
    public async Task AProofOnlyEditKeepsThePinAndShowsTheErasedCall()
    {
        using var client = new EditorConnection();
        await client.Initialize(new { checkIl = true });
        await client.Open(Policy, Baseline);
        Assert.Empty((await client.Diagnostics(Policy, 1)).EnumerateArray());
        await client.Review(Policy, 1, "pin");
        Assert.Empty((await client.Diagnostics(Policy, 1)).EnumerateArray());
        string withProof = Baseline.Replace("=> n;", "{ prove Bound(n); return n; } static lemma void Bound(int x) ensures x == x; { }");
        await client.Edit(Policy, 2, withProof);
        Assert.Empty((await client.Diagnostics(Policy, 2)).EnumerateArray());
        string hover = await client.Hover(Policy, withProof.IndexOf("Bound", StringComparison.Ordinal));
        Assert.Contains("Verified · Lemma · calls erased", hover);
        Assert.Contains("Pinned review", hover);
        await client.Edit(Policy, 3, withProof.Replace("x == x", "x > 0"));
        JsonElement errors = await client.Diagnostics(Policy, 3);
        Assert.Contains(errors.EnumerateArray(), e => e.GetProperty("code").GetString() == "ZPH2001");
        Assert.DoesNotContain(errors.EnumerateArray(), e => e.GetProperty("code").GetString() == "ZPH3001");
        await client.Shutdown();
    }

    [Fact]
    public async Task ReviewedFileCatchesWeakenedCandidateWithItsClauseDelta()
    {
        using var client = new EditorConnection();
        string text = File.ReadAllText(Example("AgentWorkflow/Weakened.zcs"));
        string original = File.ReadAllText(Example("AgentWorkflow/contracts.lock.json"));
        await client.Initialize(new { checkIl = true });
        await client.Open(Policy, text);
        Assert.Empty((await client.Diagnostics(Policy, 1)).EnumerateArray());
        JsonElement pin = await client.Review(Policy, 1, "load", original);
        Assert.Equal(Policy, pin.GetProperty("scope").GetString());
        Assert.Equal(64, pin.GetProperty("hash").GetString()!.Length);
        JsonElement error = Assert.Single((await client.Diagnostics(Policy, 1)).EnumerateArray());
        Assert.Equal("ZPH3001", error.GetProperty("code").GetString());
        Assert.Contains("− Ensures", error.GetProperty("message").GetString());
        JsonElement delta = error.GetProperty("data").GetProperty("contractChange");
        Assert.Equal("clauses", delta.GetProperty("kind").GetString());
        Assert.Equal(2, delta.GetProperty("removed").GetArrayLength());
        Assert.Equal(0, delta.GetProperty("added").GetArrayLength());

        await client.Edit(Policy, 2, File.ReadAllText(Example("AgentWorkflow/Repair.zcs")));
        Assert.Empty((await client.Diagnostics(Policy, 2)).EnumerateArray());
        JsonElement cleared = await client.Review(Policy, 2, "clear");
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("lockText").ValueKind);
        Assert.Empty((await client.Diagnostics(Policy, 2)).EnumerateArray());
        await client.Shutdown();
    }

    [Fact]
    public async Task StaleEditsMalformedReviewsAndFailedProofsCannotCreateOrReplacePins()
    {
        using var client = new EditorConnection();
        await client.Initialize();
        await client.Open(Policy, Baseline.Replace("=> n;", "=> n + 1;"));
        Assert.NotEmpty((await client.Diagnostics(Policy, 1)).EnumerateArray());
        await Invalid(1, "pin");
        await Invalid(1, "load", "{}");
        await Invalid(1, "load", "{");
        await Invalid(1, "other");
        await client.Edit(Policy, 2, Baseline);
        Assert.Empty((await client.Diagnostics(Policy, 2)).EnumerateArray());
        await Invalid(1, "pin");
        JsonElement pin = await client.Review(Policy, 2, "pin");
        Assert.Equal(1, pin.GetProperty("methodCount").GetInt32());
        Assert.Empty((await client.Diagnostics(Policy, 2)).EnumerateArray());
        await Invalid(2, "pin");
        await Invalid(1, "clear");
        await Invalid(2, "load", pin.GetProperty("lockText").GetString());
        await client.Edit(Policy, 3, Baseline.Replace("result == n", "true"));
        Assert.Equal("ZPH3001", (await client.Diagnostics(Policy, 3))[0].GetProperty("code").GetString());
        string hover = await client.Hover(Policy, Baseline.IndexOf("Cost", StringComparison.Ordinal));
        Assert.Contains("Review failed", hover);
        Assert.DoesNotContain("Verified", hover);
        await client.Shutdown();

        async Task Invalid(int version, string action, string? text = null)
        {
            JsonElement error = await client.Review(Policy, version, action, text, expectError: true);
            Assert.Equal(-32602, error.GetProperty("code").GetInt32());
        }
    }

    [Fact]
    public async Task FolderReviewFollowsDependentDocumentsAndReusesTheUnchangedCaller()
    {
        const string Caller = "file:///work/Caller.zcs";
        const string Invoker = "static class B { static verified int Rate(int n) ensures result == n; => A.Cost(n); }";
        using var client = new EditorConnection();
        await client.Initialize(new { groupByFolder = true, checkIl = true });
        await client.Open(Policy, Baseline);
        await client.Open(Caller, Invoker);
        await Accept(1);
        JsonElement pin = await client.Review(Caller, 1, "pin");
        Assert.Equal("file:///work/", pin.GetProperty("scope").GetString());
        Assert.Equal(2, pin.GetProperty("methodCount").GetInt32());
        await Accept(1);
        await client.Edit(Policy, 2, Baseline.Replace("=> n;", "=> System.Math.Max(n, n);"));
        await Accept(2);
        int position = Invoker.IndexOf("Rate", StringComparison.Ordinal);
        string hover = await client.Hover(Caller, position);
        Assert.Contains("Verified · C# + CIL", hover);
        Assert.Contains("reused", hover);
        Assert.Contains("Pinned review", hover);

        await client.Notify("textDocument/didClose", new { textDocument = new { uri = Caller } });
        Assert.Empty((await client.Diagnostics(Caller, 1)).EnumerateArray());
        JsonElement missing = (await client.Diagnostics(Policy, 2)).EnumerateArray().Single(d =>
            d.GetProperty("code").GetString() == "ZPH3001");
        Assert.Equal("removed", missing.GetProperty("data").GetProperty("contractChange").GetProperty("kind").GetString());
        await client.Open(Caller, Invoker);
        await Accept(2);
        await client.Shutdown();

        async Task Accept(int version)
        {
            Assert.Empty((await client.Diagnostics(Policy, version)).EnumerateArray());
            Assert.Empty((await client.Diagnostics(Caller, 1)).EnumerateArray());
        }
    }

    [Fact]
    public async Task RestoresExactReviewTextWithoutRecheckingUnrelatedOpenBuffers()
    {
        string text;
        using (var first = new EditorConnection())
        {
            await first.Initialize();
            await first.Open(Policy, Baseline);
            Assert.Empty((await first.Diagnostics(Policy, 1)).EnumerateArray());
            text = (await first.Review(Policy, 1, "pin")).GetProperty("lockText").GetString()!;
            Assert.Empty((await first.Diagnostics(Policy, 1)).EnumerateArray());
            await first.Shutdown();
        }

        using var client = new EditorConnection();
        await client.Initialize(new { pinnedReviews = new[] { new { scope = Policy, lockText = text } } });
        await client.Open(Policy, Baseline.Replace("result == n", "true"));
        Assert.Equal("ZPH3001", (await client.Diagnostics(Policy, 1))[0].GetProperty("code").GetString());
        const string Other = "file:///work/Alternative.zcs";
        await client.Open(Other, Baseline.Replace("result == n", "true"));
        Assert.Empty((await client.Diagnostics(Other, 1)).EnumerateArray());
        int position = Baseline.IndexOf("Cost", StringComparison.Ordinal);
        Assert.Contains("Pinned review", await client.Hover(Policy, position));
        Assert.DoesNotContain("Pinned review", await client.Hover(Other, position));
        await client.Shutdown();
    }
}
