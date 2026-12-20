using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Zephyr.LanguageServer;

namespace Zephyr.IntegrationTests;

public sealed class LanguageServerTests
{
    [Fact]
    public async Task RepairsAResultDependencyWithoutChangingTheObservation()
    {
        const string Uri = "file:///unsaved/Telemetry.zcs";
        const string Source = "using Zephyr; static class T { [Total, Pure] static verified int Project(int kind, int id) " +
            "depends on kind; => id; }";
        using var client = new EditorConnection();
        await client.Initialize(new { checkIl = true });
        await client.Open(Uri, Source);
        JsonElement issue = Assert.Single((await client.Diagnostics(Uri, 1)).EnumerateArray());
        Assert.Equal("ZPH2021", issue.GetProperty("code").GetString());
        JsonElement pair = issue.GetProperty("data").GetProperty("counterexample");
        Assert.Equal(pair.GetProperty("kind").GetString(), pair.GetProperty("$other.kind").GetString());
        Assert.NotEqual(pair.GetProperty("id").GetString(), pair.GetProperty("$other.id").GetString());
        Assert.Contains("equal results", await client.Hover(Uri, Source.IndexOf("depends", StringComparison.Ordinal)));
        await client.Edit(Uri, 2, Source.Replace("=> id;", "=> kind;"));
        Assert.Empty((await client.Diagnostics(Uri, 2)).EnumerateArray());
        await client.Shutdown();
    }

    [Fact]
    public async Task HoverAndRepairAQuantifiedGuarantee()
    {
        const string Uri = "file:///unsaved/Receipt.zcs";
        const string Source = "static class C { static verified void Check(System.ReadOnlySpan<int> data) " +
            "requires data.Length == 2 && data[0] == data[1]; " +
            "ensures !exists(i in 1..data.Length, xs = data => xs[i] == xs[i - 1]); " +
            "ensures forall(x in data => x == x); { } }";
        using var client = new EditorConnection();
        await client.Initialize(new { checkIl = true });
        await client.Open(Uri, Source);
        JsonElement issue = Assert.Single((await client.Diagnostics(Uri, 1)).EnumerateArray());
        Assert.Equal("ZPH2001", issue.GetProperty("code").GetString());
        Assert.Equal("1", issue.GetProperty("data").GetProperty("counterexample").GetProperty("$index").GetString());
        int character = Source.IndexOf("exists", StringComparison.Ordinal);
        Assert.Contains("at least one", await client.Hover(Uri, character));
        Assert.Contains("half-open", await client.Hover(Uri, Source.IndexOf("forall", StringComparison.Ordinal)));
        var position = new { textDocument = new { uri = Uri }, position = new { line = 0, character } };
        JsonElement completions = await client.Request("textDocument/completion", position);
        foreach (string keyword in new[] { "forall", "exists" })
        {
            Assert.Contains(completions.EnumerateArray(), item => item.GetProperty("label").GetString() == keyword);
        }

        await client.Edit(Uri, 2, Source.Replace("!exists", "exists", StringComparison.Ordinal));
        Assert.Empty((await client.Diagnostics(Uri, 2)).EnumerateArray());
        await client.Shutdown();
    }

    [Fact]
    public async Task NavigatesAndRebindsNamedRefinementsInAnOpenFolder()
    {
        const string Library = "file:///refinements/A.zcs";
        const string Rules = "static class Rules { public static refinement Valid(int n) => n >= 0; }";
        const string Caller = "file:///refinements/B.zcs";
        const string Policy = "static class B { static verified Rules.Valid F() => 0; }";
        using var client = new EditorConnection();
        await client.Initialize(new { groupByFolder = true, checkIl = true });
        await client.Open(Library, Rules);
        Assert.Empty((await client.Diagnostics(Library, 1)).EnumerateArray());
        await client.Open(Caller, Policy);
        Assert.Empty((await client.Diagnostics(Library, 1)).EnumerateArray());
        Assert.Empty((await client.Diagnostics(Caller, 1)).EnumerateArray());
        int character = Policy.IndexOf("Valid", StringComparison.Ordinal);
        string hover = await client.Hover(Caller, character);
        Assert.Contains("Verified · C# + CIL", hover);
        Assert.Contains("n >= 0", hover);
        var position = new { textDocument = new { uri = Caller }, position = new { line = 0, character } };
        var definitions = await client.Request("textDocument/definition", position);
        Assert.Equal(Library, definitions[0].GetProperty("uri").GetString());
        Assert.Equal(Rules.IndexOf("Valid", StringComparison.Ordinal),
            definitions[0].GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());
        var completions = await client.Request("textDocument/completion", position);
        Assert.Contains(completions.EnumerateArray(), item => item.GetProperty("label").GetString() == "refinement");

        await client.Edit(Library, 2, Rules.Replace(">= 0", "> 0"));
        Assert.Empty((await client.Diagnostics(Library, 2)).EnumerateArray());
        JsonElement error = Assert.Single((await client.Diagnostics(Caller, 1)).EnumerateArray());
        Assert.Equal("ZPH2001", error.GetProperty("code").GetString());
        Assert.Equal(Policy.IndexOf("Rules.Valid", StringComparison.Ordinal),
            error.GetProperty("relatedInformation")[0].GetProperty("location").GetProperty("range")
                .GetProperty("start").GetProperty("character").GetInt32());
        await client.Edit(Caller, 2, Policy.Replace("=> 0", "=> 1"));
        Assert.Empty((await client.Diagnostics(Library, 2)).EnumerateArray());
        Assert.Empty((await client.Diagnostics(Caller, 2)).EnumerateArray());
        await client.Shutdown();
    }

    [Theory]
    [InlineData("file:///unsaved/Budget.zcs")]
    [InlineData("untitled:Untitled-1")]
    public async Task EditorCanVerifyRepairInspectAndNavigateAnUnsavedDocument(string uri)
    {
        using var client = new EditorConnection();
        const string Source = """
            static class C
            {
                /* π */ static verified int Cost(int n) ensures result == n; => n + 1;
                static verified int Caller(int n) => Cost(n);
            }
            """;
        string line = Source.Split('\n')[2];
        int function = line.IndexOf("Cost", StringComparison.Ordinal);
        int addition = line.IndexOf(" + 1", StringComparison.Ordinal);

        var document = new { uri };
        object Position(int row, int column) => new { textDocument = document, position = new { line = row, character = column } };
        await client.Initialize();
        await client.Notify("textDocument/didOpen", new { textDocument = new { uri, languageId = "zephyr", version = 1, text = Source } });
        JsonElement published = await client.Read();
        Assert.Equal("textDocument/publishDiagnostics", published.GetProperty("method").GetString());
        JsonElement diagnostics = published.GetProperty("params").GetProperty("diagnostics");
        JsonElement bad = diagnostics[0];
        Assert.Equal("ZPH2001", bad.GetProperty("code").GetString());
        Assert.Equal(2, bad.GetProperty("range").GetProperty("start").GetProperty("line").GetInt32());
        Assert.Equal(line.IndexOf("result", StringComparison.Ordinal),
            bad.GetProperty("relatedInformation")[0].GetProperty("location").GetProperty("range")
                .GetProperty("start").GetProperty("character").GetInt32());
        Assert.Contains("Witness", bad.GetProperty("message").GetString());

        await client.Notify("textDocument/didChange", new
        {
            textDocument = new { uri, version = 2 },
            contentChanges = new[]
            {
                new
                {
                    range = new { start = new { line = 2, character = addition }, end = new { line = 2, character = addition + 4 } },
                    text = ""
                }
            }
        });
        JsonElement clean = (await client.Read()).GetProperty("params");
        Assert.Equal(2, clean.GetProperty("version").GetInt32());
        Assert.Equal(0, clean.GetProperty("diagnostics").GetArrayLength());

        JsonElement hover = await client.Request("textDocument/hover", Position(2, function + 2));
        Assert.Contains("Verified", hover.GetProperty("contents").GetProperty("value").GetString());
        JsonElement symbols = await client.Request("textDocument/documentSymbol", new { textDocument = document });
        Assert.Equal(2, symbols.GetArrayLength());
        JsonElement completions = await client.Request("textDocument/completion", Position(2, function));
        Assert.Contains(completions.EnumerateArray(), item => item.GetProperty("label").GetString() == "invariant");
        int call = Source.Split('\n')[3].IndexOf("Cost", StringComparison.Ordinal);
        JsonElement definitions = await client.Request("textDocument/definition", Position(3, call + 1));
        Assert.Equal(uri, definitions[0].GetProperty("uri").GetString());
        Assert.Equal(function, definitions[0].GetProperty("range").GetProperty("start").GetProperty("character").GetInt32());

        await client.Notify("textDocument/didClose", new { textDocument = document });
        Assert.Equal(0, (await client.Read()).GetProperty("params").GetProperty("diagnostics").GetArrayLength());
        await client.Shutdown();
    }

    [Fact]
    public async Task FramingUsesBytesAndPreservesMessageBoundaries()
    {
        using var input = new MemoryStream();
        for (int i = 0; i < 2; i++)
        {
            byte[] body = Encoding.UTF8.GetBytes("{\"text\":\"π🌀\"}");
            input.Write(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\nContent-Type: application/vscode-jsonrpc; charset=utf-8\r\n\r\n"));
            input.Write(body);
        }

        input.Position = 0;
        using var wire = new Protocol(input, Stream.Null);
        Assert.Equal("π🌀", (await wire.ReadAsync(default))!.Value.GetProperty("text").GetString());
        Assert.Equal("π🌀", (await wire.ReadAsync(default))!.Value.GetProperty("text").GetString());
        Assert.Null(await wire.ReadAsync(default));
    }

    [Fact]
    public void NeverRollsBackToAStaleDocument()
    {
        OpenDocument before = OpenDocument.Create("file:///edit.zcs", 9, "a");
        JsonElement edits = JsonSerializer.SerializeToElement(new[] { new { text = "updated" } });
        Assert.Same(before, before.Change(8, edits));
        Assert.Equal("updated", before.Change(10, edits).Source.Text.ToString());
    }
}
