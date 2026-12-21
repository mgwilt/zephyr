using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
CancellationToken token = deadline.Token;
string home = AppContext.BaseDirectory;
var transport = new StdioClientTransport(new StdioClientTransportOptions
{
    Name = "zephyr",
    Command = args.Length == 0 ? "dotnet" : args[0],
    Arguments = args.Length == 0 ? [Path.Combine(home, "Zephyr.Mcp.dll")] : []
});
await using McpClient client = await McpClient.CreateAsync(transport, cancellationToken: token);

string Read(string name) => File.ReadAllText(Path.Combine(home, "inputs", name));
object[] Sources(string name) => [new { path = "ToolBudget.zcs", text = Read(name + ".zcs") }];

async Task<JsonElement> Call(string tool, Dictionary<string, object?> arguments)
{
    CallToolResult result = await client.CallToolAsync(tool, arguments, cancellationToken: token);
    if (result.IsError == true || result.StructuredContent == null)
    {
        throw new InvalidOperationException($"The server could not process {tool}.");
    }

    return result.StructuredContent.Value;
}

// In CI the lock comes from a trusted revision. An agent may propose code but
// must not be allowed to replace this input to make its own change pass.
JsonElement reviewed = JsonSerializer.Deserialize<JsonElement>(Read("contracts.lock.json"));
bool repaired = false;
foreach (string candidate in new[] { "Regression", "Weakened", "Repair" })
{
    JsonElement check = await Call("zephyr_verify", new()
    {
        ["sources"] = Sources(candidate),
        ["contractLock"] = reviewed,
        ["checkIl"] = true
    });
    if (!check.GetProperty("success").GetBoolean())
    {
        JsonElement error = check.GetProperty("diagnostics")[0];
        string? code = error.GetProperty("code").GetString();
        Console.WriteLine($"{candidate} rejected with {code} on line {error.GetProperty("location").GetProperty("line")}");
        if (error.TryGetProperty("counterexample", out JsonElement witness))
        {
            Console.WriteLine($"  Reproduce with {witness}");
        }

        if (error.TryGetProperty("contractChange", out JsonElement edit))
        {
            foreach (JsonElement removed in edit.GetProperty("removed").EnumerateArray())
            {
                Console.WriteLine($"  Removed reviewed clause  {removed}");
            }
        }

        JsonElement hint = await Call("zephyr_explain", new() { ["code"] = code });
        Console.WriteLine($"  {hint.GetProperty("explanation")}");
        continue;
    }

    JsonElement comparison = await Call("zephyr_compare", new()
    {
        ["baseline"] = Sources("Baseline"),
        ["candidate"] = Sources(candidate)
    });
    if (comparison.GetProperty("success").GetBoolean())
    {
        Console.WriteLine($"{candidate} preserves the reviewed contract and original behavior.");
        repaired = candidate == "Repair";
        break;
    }
}

if (!repaired)
{
    return 1;
}

// The maintainer explicitly wants a broader policy. A strict lock check
// rejects every edit, including improvements. Keep the reviewed revision
// fixed and ask which proposals respect all of its existing callers.
JsonElement policy = JsonSerializer.Deserialize<JsonElement>(Read("upgrade/contracts.lock.json"));
object[] Policy(string name) => [new { path = name + ".zcs", text = Read($"upgrade/{name}.zcs") }];
foreach (string candidate in new[] { "Restricted", "Weakened", "Expanded" })
{
    JsonElement review = await Call("zephyr_refine", new()
    {
        ["baseline"] = Policy("Reviewed"),
        ["candidate"] = Policy(candidate),
        ["contractLock"] = policy,
        ["checkIl"] = true
    });
    bool accepted = review.GetProperty("success").GetBoolean();
    if (accepted != (candidate == "Expanded"))
    {
        Console.Error.WriteLine(review);
        return 1;
    }

    if (accepted)
    {
        Console.WriteLine($"{candidate} accepts every old request and preserves the spending limits.");
        continue;
    }

    JsonElement error = review.GetProperty("diagnostics")[0];
    JsonElement witness = error.GetProperty("counterexample");
    Console.WriteLine($"{candidate} rejected with {error.GetProperty("code")}");
    Console.WriteLine(witness.TryGetProperty("$allowedResult", out JsonElement grant)
        ? $"  The contract permits granting {grant} when only {witness.GetProperty("available")} are available."
        : $"  A request for {witness.GetProperty("requested")} tokens used to be valid.");
}

// Another agent proposes a transcript masking optimization. The contract
// leaves the marker unspecified. Compare with the reviewed implementation
// before advancing any patch to a native build.
object[] Transcript(string text) => [new { path = "Transcript.zcs", text }];
object[] baseline = Transcript(Read("transcript/Reference.zcs"));
JsonElement maskLock = JsonSerializer.Deserialize<JsonElement>(Read("transcript/contracts.lock.json"));
foreach (string candidate in new[] { "ChangedMarker", "SkipUnchanged", "Fill", "ReverseChangedMarker", "Reverse" })
{
    // The faulty reverse scan updates its invariant along with the store.
    // The proposal still passes the public contract on its own.
    object[] proposal = Transcript(candidate == "ReverseChangedMarker"
        ? Read("transcript/Reverse.zcs").Replace("'*'", "'#'", StringComparison.Ordinal)
        : Read($"transcript/{candidate}.zcs"));
    JsonElement comparison = await Call("zephyr_compare", new()
    {
        ["baseline"] = baseline,
        ["candidate"] = proposal,
        ["contractLock"] = maskLock
    });
    bool changed = candidate is "ChangedMarker" or "ReverseChangedMarker";
    if (!comparison.GetProperty("success").GetBoolean())
    {
        JsonElement failure = comparison.GetProperty("diagnostics")[0];
        if (!changed || failure.GetProperty("code").GetString() != "ZPH4002" ||
            !failure.TryGetProperty("counterexample", out JsonElement witness))
        {
            Console.Error.WriteLine(failure);
            return 1;
        }

        Console.WriteLine($"{candidate} rejected at {witness.GetProperty("$buffer")}[{witness.GetProperty("$index")}]");
        string actual = candidate == "ChangedMarker" ? "$cilElement" : "$candidateElement";
        Console.WriteLine($"  Expected {witness.GetProperty("$sourceElement")}, got {witness.GetProperty(actual)}.");
        continue;
    }

    if (changed)
    {
        Console.Error.WriteLine("A changed marker passed comparison.");
        return 1;
    }

    foreach (string target in new[] { "linux-arm64", "linux-x64" })
    {
        JsonElement build = await Call("zephyr_verify", new()
        {
            ["sources"] = proposal,
            ["contractLock"] = maskLock,
            ["nativeTarget"] = target
        });
        if (!build.GetProperty("success").GetBoolean())
        {
            Console.Error.WriteLine(build.GetProperty("diagnostics"));
            return 1;
        }

        Console.WriteLine($"{candidate} preserves the output. {target} object SHA-256 = {build.GetProperty("nativeObjectSha256")}");
    }
}

return 0;
