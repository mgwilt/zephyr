using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentHost;

const int Budget = 100;
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    RespectRequiredConstructorParameters = true,
    RespectNullableAnnotations = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false
};

// The host owns approvals and tool classifications. Proposals cannot supply them.
// This example records decisions only. It never dispatches real tools.
var approvals = new HashSet<Proposal> { new("patch-02", "patch", 35, false) };
var seen = new HashSet<string>(StringComparer.Ordinal);
int spent = 0;
int accepted = 0;
string path = args.Length == 0 ? Path.Combine(AppContext.BaseDirectory, "proposals.jsonl") : args[0];
foreach (string line in File.ReadLines(path))
{
    Proposal? proposal = null;
    int charge = 0;
    string decision;
    try
    {
        proposal = JsonSerializer.Deserialize<Proposal>(line, options);
        if (proposal == null || string.IsNullOrWhiteSpace(proposal.Id))
        {
            decision = "invalid";
        }
        else if (!seen.Add(proposal.Id))
        {
            decision = "duplicate";
        }
        else if (proposal.Tool is not ("inspect" or "test" or "patch"))
        {
            decision = "unknown-tool";
        }
        else
        {
            charge = Planner.ChargeChecked(Budget, spent, proposal.Tokens, proposal.Tool == "patch",
                protectedWorkspace: true, approvals.Contains(proposal), proposal.DryRun);
            decision = charge > 0 ? "accepted" : "denied";
        }
    }
    catch (Exception error) when (error is JsonException or ArgumentException)
    {
        decision = "invalid";
    }

    if (charge != 0)
    {
        spent = checked(spent + charge);
        accepted++;
    }

    Console.WriteLine(JsonSerializer.Serialize(new { proposal?.Id, decision, charge, spent }, options));
}

return args.Length == 0 && (spent != Budget || accepted != 3) ? 1 : 0;

internal sealed record Proposal(string Id, string Tool, int Tokens, bool DryRun);
