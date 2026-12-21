using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Zephyr.IntegrationTests;

public sealed class ExampleTests : CliFixture
{
    [Theory]
    [InlineData("AgentPolicies", 9, true)]
    [InlineData("AgentAccounting", 5, true)]
    [InlineData("AgentAllowance/Policy", 7, true)]
    [InlineData("AgentBatch/Policy", 1, true)]
    [InlineData("AgentCommands/Policy", 3, true)]
    [InlineData("AgentContext/Policy", 2, true)]
    [InlineData("AgentDecisions/Policy", 4, true)]
    [InlineData("AgentDispatch/Policy", 5, true)]
    [InlineData("AgentEnvelope/Policy", 4, true)]
    [InlineData("AgentEvents", 3, true)]
    [InlineData("AgentFrames/Policy", 1, true)]
    [InlineData("AgentFrames/Managed", 3, true)]
    [InlineData("AgentHandoff", 3, true)]
    [InlineData("AgentInbox/Policy", 5, true)]
    [InlineData("AgentOutbox/Policy", 3, true)]
    [InlineData("AgentOutbox/Bulk", 3, true)]
    [InlineData("AgentProofs", 2, true)]
    [InlineData("AgentQuotas", 1, true)]
    [InlineData("AgentReplay", 3, true)]
    [InlineData("AgentStream", 5, true)]
    [InlineData("AgentTelemetry/Policy", 4, true)]
    [InlineData("AgentPermissions", 2, true)]
    [InlineData("AgentPlan/Policy", 3, true)]
    [InlineData("AgentLemmas", 3, true)]
    [InlineData("AgentLeases/Policy", 8, true)]
    [InlineData("AgentRules", 4, true)]
    [InlineData("NativeBuffers", 6, true)]
    [InlineData("NativeTuples", 1, true)]
    [InlineData("ServiceKernels", 7, true)]
    [InlineData("Buffers", 18, false)]
    [InlineData("Buffers", 18, true)]
    [InlineData("ControlFlow", 5, false)]
    [InlineData("ControlFlow", 5, true)]
    public async Task ChecksEveryMethodInSuite(string folder, int count, bool il)
    {
        string[] arguments = il ? ["verify", Example(folder), "--format", "json", "--all", "--il"]
            : ["verify", Example(folder), "--all", "--json"];
        Execution run = await Run(0, arguments);
        Assert.Equal(count, run.Json.GetProperty("methods").GetArrayLength());
        Assert.True(run.Json.GetProperty("success").GetBoolean());
        Assert.Equal(il ? "csharp+cil" : "csharp", run.Json.GetProperty("target").GetString());
    }

    [Fact]
    public async Task SchedulingDirectlyCanLoseAnApprovedItem()
    {
        string source = File.ReadAllText(Example("AgentBatch/Policy/Dispatch.zcs"));
        int start = source.IndexOf("Span<byte> staged", StringComparison.Ordinal);
        int end = source.IndexOf("return true;", start, StringComparison.Ordinal);
        string patch = FilePath("Direct.zcs");
        File.WriteAllText(patch, source[..start] + """
            output[0] = approved[first];
            output[1] = approved[second];
            output[2] = approved[third];
            output[3] = approved[fourth];
            """ + source[end..]);
        var broken = await Run(1, "verify", patch, "--all", "--il", "--checked",
            "--lock", Example("AgentBatch/contracts.lock.json"), "--format", "agent");
        var issue = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", issue.GetProperty("code").GetString());
        var witness = issue.GetProperty("counterexample");
        Assert.Equal("true", witness.GetProperty("$result").GetString());

        // Replay the reported overlap. A legal permutation of four slots
        // must produce different bytes under at least one direct store.
        int Input(string key) => int.Parse(witness.GetProperty(key).GetString()!);
        int delta = Input("output.Start") - Input("approved.Start");
        Assert.InRange(delta, -3, 3);
        int order = Input("order");
        int[] slots = [order & 3, (order >> 2) & 3, (order >> 4) & 3, order >> 6];
        Assert.Equal(4, slots.Distinct().Count());
        int[] items = Enumerable.Range(0, 4).Select(i => Input($"approved[{i}]")).ToArray();
        int[] queue = new int[10];
        items.CopyTo(queue, 3);
        for (int i = 0; i < 4; i++)
        {
            queue[3 + delta + i] = queue[3 + slots[i]];
        }

        Assert.Contains(Enumerable.Range(0, 4), i => queue[3 + delta + i] != items[slots[i]]);
    }

    [Fact]
    public async Task TheLastWorkerInTheOutboxCanBeADuplicate()
    {
        string source = File.ReadAllText(Example("AgentOutbox/Bulk/Pending.zcs"));
        string patch = FilePath("First.zcs");
        File.WriteAllText(patch, source.Replace("LastIndexOf", "IndexOf", StringComparison.Ordinal));
        var broken = await Run(1, "verify", patch, "--all", "--il", "--checked",
            "--lock", Example("AgentOutbox/contracts.lock.json"), "--format", "agent");
        var issue = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", issue.GetProperty("code").GetString());
        var witness = issue.GetProperty("counterexample");
        int first = int.Parse(witness.GetProperty("$result").GetString()!);
        int later = int.Parse(witness.GetProperty("$index").GetString()!);
        Assert.True(first >= 0 && first < later);
        Assert.Equal(witness.GetProperty("worker").GetString(), witness.GetProperty($"pending[{first}]").GetString());
        Assert.Equal(witness.GetProperty("worker").GetString(), witness.GetProperty($"pending[{later}]").GetString());
    }

    [Fact]
    public async Task ReturningTheLastTerminatorMergesTwoRequests()
    {
        string source = File.ReadAllText(Example("AgentInbox/Policy/Records.zcs"));
        string patch = FilePath("Records.zcs");
        File.WriteAllText(patch, source.Replace("=> batch.IndexOf(", "=> batch.LastIndexOf(", StringComparison.Ordinal));
        var broken = await Run(1, "verify", patch, "--all", "--il", "--checked",
            "--lock", Example("AgentInbox/contracts.lock.json"), "--format", "agent");
        var issue = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", issue.GetProperty("code").GetString());
        Assert.Contains("Records.NextBytes", issue.GetProperty("method").GetString());
        JsonElement witness = issue.GetProperty("counterexample");
        Assert.Equal("2", witness.GetProperty("batch.Length").GetString());
        Assert.Equal("10", witness.GetProperty("batch[0]").GetString());
        Assert.Equal("10", witness.GetProperty("batch[1]").GetString());
        Assert.Equal("0", witness.GetProperty("$index").GetString());
        Assert.Equal("2", witness.GetProperty("$result").GetString());
    }

    [Fact]
    public async Task AValidPositionDoesNotEstablishWholePlanApproval()
    {
        string original = File.ReadAllText(Example("AgentPlan/Policy/ApprovalBatch.zcs"));
        string candidate = FilePath("ApprovalBatch.zcs");
        string review = Example("AgentPlan/contracts.lock.json");
        string[] checks = ["--all", "--il", "--checked", "--lock", review, "--format", "agent"];
        File.WriteAllText(candidate, original.Replace(" || !Valid(decisions)", "", StringComparison.Ordinal));
        Execution skipped = await Run(1, ["verify", candidate, .. checks]);
        JsonElement error = skipped.Json.GetProperty("diagnostics")[0];
        Assert.Equal("ZPH2002", error.GetProperty("code").GetString());
        Assert.Contains("ApprovalBatch.CanRun", error.GetProperty("method").GetString());
        JsonElement witness = error.GetProperty("counterexample");
        Assert.Equal("0", witness.GetProperty("$index").GetString());
        Assert.Equal("0", witness.GetProperty("$value").GetString());

        const string Condition = "decision != 1 && decision != 2";
        File.WriteAllText(candidate, original.Replace(Condition, "decision > 2", StringComparison.Ordinal));
        Execution zero = await Run(1, ["verify", candidate, .. checks]);
        JsonElement invalid = zero.Json.GetProperty("diagnostics").EnumerateArray()
            .Single(d => d.GetProperty("code").GetString() == "ZPH2009");
        Assert.Equal("0", invalid.GetProperty("counterexample").GetProperty("$value").GetString());
        File.WriteAllText(candidate, original.Replace(Condition, "decision is < 1 or > 2", StringComparison.Ordinal));
        await Run(0, ["verify", candidate, .. checks]);
    }

    [Fact]
    public async Task APlanSearchCanReplaceTheValidatorButCannotWidenItsDomain()
    {
        string baseline = Example("AgentPlan/Policy");
        string search = Example("AgentPlan/Search");
        string review = Example("AgentPlan/contracts.lock.json");
        string[] checks = ["--all", "--checked", "--lock", review, "--format", "agent"];
        await Run(0, ["compare", baseline, search, .. checks]);
        string wider = FilePath("Wider.zcs");
        string candidate = File.ReadAllText(Example("AgentPlan/Search/ApprovalBatch.zcs"));
        File.WriteAllText(wider, candidate.Replace("ExceptInRange((byte)1", "ExceptInRange((byte)0", StringComparison.Ordinal));
        Execution failed = await Run(1, ["verify", wider, "--il", .. checks]);
        JsonElement invalid = failed.Json.GetProperty("diagnostics").EnumerateArray()
            .Single(d => d.GetProperty("code").GetString() == "ZPH2001");
        Assert.Equal("0", invalid.GetProperty("counterexample").GetProperty("decisions[0]").GetString());
    }

    [Fact]
    public async Task AnAgentCannotWidenAnExactCommandToAPrefix()
    {
        string original = File.ReadAllText(Example("AgentCommands/Policy/Protocol.zcs"));
        string candidate = FilePath("Protocol.zcs");
        string review = Example("AgentCommands/contracts.lock.json");
        string[] checks = ["--all", "--il", "--checked", "--lock", review, "--format", "agent"];
        File.WriteAllText(candidate, original.Replace("if (name.SequenceEqual(\"read\"u8))",
            "if (name.StartsWith(\"read\"u8))", StringComparison.Ordinal));
        Execution widened = await Run(1, ["verify", candidate, .. checks]);
        JsonElement failure = widened.Json.GetProperty("diagnostics")[0];
        Assert.Equal("ZPH2001", failure.GetProperty("code").GetString());
        JsonElement witness = failure.GetProperty("counterexample");
        Assert.True(int.Parse(witness.GetProperty("name.Length").GetString()!,
            System.Globalization.CultureInfo.InvariantCulture) > 4);
        foreach ((int index, byte value) in "read"u8.ToArray().Index())
        {
            Assert.Equal(value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                witness.GetProperty($"name[{index}]").GetString());
        }

        File.WriteAllText(candidate, original.Replace("name.SequenceEqual(\"read\"u8)",
            "name.StartsWith(\"read\"u8)", StringComparison.Ordinal));
        Execution caller = await Run(1, "verify", candidate, "--all", "--il", "--checked", "--format", "agent");
        JsonElement downstream = caller.Json.GetProperty("diagnostics")[0];
        Assert.Equal("ZPH2001", downstream.GetProperty("code").GetString());
        Assert.Contains("Protocol.Parse", downstream.GetProperty("method").GetString());

        File.WriteAllText(candidate, original.Replace(".SequenceEqual(\"read\"u8)",
            ".StartsWith(\"read\"u8)", StringComparison.Ordinal));
        await Run(0, "verify", candidate, "--all", "--il", "--checked");
        Execution weakened = await Run(1, ["verify", candidate, .. checks]);
        Assert.Equal("ZPH3001", weakened.Json.GetProperty("diagnostics")[0].GetProperty("code").GetString());

        File.WriteAllText(candidate, original);
        string[] arguments = [candidate, "--all", "--checked", "--lock", review, "--target", "linux-x64",
            "--bindings", FilePath("Protocol.g.cs"), "--evidence", FilePath("calls.json"),
            "--certificate", FilePath("calls.cert.json")];
        string binary = FilePath("calls.o");
        await Run(0, ["native", .. arguments, "-o", binary]);
        await Run(0, ["replay", .. arguments, "--binary", binary]);
    }

    [Fact]
    public async Task CertifiesNestedPermissionScansAndIdentifiesBothPositionsInADuplicate()
    {
        string[] options = [Example("AgentPermissions"), "--lock", Example("AgentPermissions/contracts.lock.json"), "--all",
            "--target", "linux-arm64", "--evidence", FilePath("batch.json"), "--certificate", FilePath("batch.cert.json")];
        await Run(0, ["verify", .. options]);
        await Run(0, ["replay", .. options]);
        Execution denied = await Run(1, "verify", Example("Counterexamples/DuplicateApproval.zcs"), "--json");
        JsonElement witness = denied.Json.GetProperty("diagnostics")[0].GetProperty("counterexample");
        Assert.Equal("0", witness.GetProperty("$leftIndex").GetString());
        Assert.Equal("2", witness.GetProperty("$rightIndex").GetString());
        Assert.Equal(witness.GetProperty("$left").GetString(), witness.GetProperty("$right").GetString());
        Assert.NotEqual(witness.GetProperty("ids[1]").GetString(), witness.GetProperty("$right").GetString());
    }

    [Fact]
    public async Task AReplayedReceiptIsRejectedEvenIfAllOtherIdsIncrease()
    {
        string original = File.ReadAllText(Example("AgentReplay/ReceiptLog.zcs"));
        string patch = FilePath("ReceiptLog.zcs");
        File.WriteAllText(patch, original.Replace("if (sequence[i] <=", "if (sequence[i] <", StringComparison.Ordinal));
        string[] options = ["--all", "--il", "--checked", "--lock", Example("AgentReplay/contracts.lock.json")];
        Execution broken = await Run(1, ["verify", patch, .. options, "--format", "agent"]);
        JsonElement issue = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2009", issue.GetProperty("code").GetString());
        JsonElement witness = issue.GetProperty("counterexample");
        Assert.Equal("2", witness.GetProperty("sequence.Length").GetString());
        Assert.Equal("1", witness.GetProperty("$index").GetString());
        Assert.Equal(witness.GetProperty("sequence[0]").GetString(), witness.GetProperty("sequence[1]").GetString());
        File.WriteAllText(patch, original);
        await Run(0, ["verify", patch, .. options, "--evidence", FilePath("proof.json"),
            "--certificate", FilePath("certificate.json")]);
    }

    [Fact]
    public async Task FramingMustCaptureTheBodyBeforeWritingAnOverlappingHeader()
    {
        string original = File.ReadAllText(Example("AgentFrames/Managed/Outgoing.zcs"));
        string patch = FilePath("Outgoing.zcs");
        File.WriteAllText(patch, original.Replace("ReadOnlySpan<byte> header =",
            "output[0] = 1; ReadOnlySpan<byte> header =", StringComparison.Ordinal));
        string[] options = [Example("AgentFrames/Policy"), Example("AgentFrames/Managed/Audit.zcs"), patch,
            "--all", "--il", "--checked", "--lock", Example("AgentFrames/contracts.lock.json"), .. ProofTimeout];
        Execution broken = await Run(1, ["verify", .. options, "--format", "agent"]);
        JsonElement issue = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", issue.GetProperty("code").GetString());
        Assert.Contains("PrefixEquals", issue.GetProperty("message").GetString());
        JsonElement witness = issue.GetProperty("counterexample");
        long start = long.Parse(witness.GetProperty("body.Start").GetString()!);
        long output = long.Parse(witness.GetProperty("output.Start").GetString()!);
        long size = long.Parse(witness.GetProperty("body.Length").GetString()!);
        Assert.InRange(output - start, 0, size - 1);
        Assert.NotEqual("1", witness.GetProperty("output[0]").GetString());
    }

    [Fact]
    public async Task AProposalCannotCarryUncountedBytes()
    {
        string original = File.ReadAllText(Example("AgentFrames/Policy/Commands.zcs"));
        string patch = FilePath("Commands.zcs");
        File.WriteAllText(patch, original.Replace("body.Length == size", "body.Length >= size", StringComparison.Ordinal));
        string[] options = [patch, Example("AgentFrames/Managed"), "--all", "--il", "--checked",
            "--lock", Example("AgentFrames/contracts.lock.json")];
        Execution broken = await Run(1, ["verify", .. options, "--format", "agent"]);
        JsonElement issue = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", issue.GetProperty("code").GetString());
        JsonElement witness = issue.GetProperty("counterexample");
        Assert.Equal("1", witness.GetProperty("request[0]").GetString());
        Assert.Equal("2", witness.GetProperty("request[1]").GetString());
        Assert.Equal("2", witness.GetProperty("$result").GetString());
        int declared = int.Parse(witness.GetProperty("request[2]").GetString()!);
        int actual = int.Parse(witness.GetProperty("request.Length").GetString()!) - 4;
        Assert.InRange(declared, 1, actual - 1);

        File.WriteAllText(patch, original);
        await Run(0, ["verify", .. options]);
    }

    [Fact]
    public async Task ReservingSpaceMustMoveThePayloadBeforeClearingItsHeader()
    {
        string source = File.ReadAllText(Example("AgentStream/ToolOutput.zcs"));
        const string copy = "frame[..^size].CopyTo(frame[size..]);";
        const string clear = "frame[..size].Clear();";
        string file = FilePath("ToolOutput.zcs");
        File.WriteAllText(file, source.Replace(clear, "", StringComparison.Ordinal)
            .Replace(copy, clear + Environment.NewLine + copy, StringComparison.Ordinal));
        string[] options = ["--all", "--checked", "--lock", Example("AgentStream/contracts.lock.json")];
        Execution broken = await Run(1, ["verify", file, .. options, "--il", "--format", "agent"]);
        JsonElement issue = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", issue.GetProperty("code").GetString());
        JsonElement witness = issue.GetProperty("counterexample");
        Assert.Equal("2", witness.GetProperty("frame.Length").GetString());
        Assert.Equal("1", witness.GetProperty("size").GetString());
        Assert.Equal("0", witness.GetProperty("$index").GetString());
        Assert.Equal("0", witness.GetProperty("$left").GetString());
        Assert.NotEqual("0", witness.GetProperty("$right").GetString());
        Assert.Equal(witness.GetProperty("frame[0]").GetString(), witness.GetProperty("$right").GetString());

        File.WriteAllText(file, source);
        string output = FilePath("stream.o");
        string[] proof = [file, .. options, "--target", "linux-x64", "--evidence", FilePath("stream.proof.json"),
            "--certificate", FilePath("stream.cert.json"), "--bindings", FilePath("Stream.g.cs")];
        await Run(0, ["native", .. proof, "-o", output]);
        await Run(0, ["replay", .. proof, "--binary", output]);
    }

    [Fact]
    public async Task DroppingAContextMessageMustClearTheVacatedBytes()
    {
        string original = File.ReadAllText(Example("AgentContext/Policy/ContextWindow.zcs"));
        string patch = FilePath("ContextWindow.zcs");
        File.WriteAllText(patch, original.Replace("storage.AsSpan(remaining..used).Clear();", "", StringComparison.Ordinal));
        Execution broken = await Run(1, "verify", patch, "--all", "--il", "--checked",
            "--lock", Example("AgentContext/contracts.lock.json"), "--format", "agent");
        JsonElement issue = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", issue.GetProperty("code").GetString());
        JsonElement witness = issue.GetProperty("counterexample");
        Assert.NotEqual("0", witness.GetProperty("$value").GetString());
        int removed = int.Parse(witness.GetProperty("count").GetString()!);
        Assert.InRange(int.Parse(witness.GetProperty("$index").GetString()!), 0, removed - 1);
    }

    [Fact]
    public async Task ChangingTheRevisionByteOrderViolatesTheReviewedProtocol()
    {
        string source = File.ReadAllText(Example("AgentEnvelope/Policy/Patch.zcs"));
        string candidate = FilePath("Patch.zcs");
        File.WriteAllText(candidate, source.Replace("WriteUInt32LittleEndian(frame", "WriteUInt32BigEndian(frame"));
        Execution broken = await Run(1, "verify", candidate, "--all", "--checked",
            "--lock", Example("AgentEnvelope/contracts.lock.json"), "--format", "agent");
        JsonElement issue = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", issue.GetProperty("code").GetString());
        JsonElement witness = issue.GetProperty("counterexample");
        Assert.Equal("true", witness.GetProperty("$result").GetString());
        uint revision = uint.Parse(witness.GetProperty("revision").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.NotEqual(revision, System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(revision));
        Assert.NotEqual("0", witness.GetProperty("request").GetString());
    }

    [Fact]
    public async Task CompletionMustMatchTheApprovedAttemptEvenForTheSameWorker()
    {
        string policy = File.ReadAllText(Example("AgentLeases/Policy/Work.zcs"));
        string candidate = FilePath("Work.zcs");
        File.WriteAllText(candidate, policy.Replace("if (!Owns(lease, worker, generation))",
            "if (lease.State != Phase.Running || lease.Owner != worker)"));
        Execution broken = await Run(1, "verify", candidate, "--all", "--checked",
            "--lock", Example("AgentLeases/contracts.lock.json"), "--json");
        JsonElement issue = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray(),
            d => d.GetProperty("code").GetString() == "ZPH2001");
        JsonElement witness = issue.GetProperty("counterexample");
        Assert.Equal(witness.GetProperty("worker").GetString(), witness.GetProperty("lease.Owner").GetString());
        Assert.NotEqual(witness.GetProperty("generation").GetString(), witness.GetProperty("lease.Generation").GetString());
        Assert.Equal("1", witness.GetProperty("lease.State").GetString());
        Assert.Equal("0", witness.GetProperty("$result.Owner").GetString());
        Assert.DoesNotContain("ZPH3001", broken.Output);
    }

    [Fact]
    public async Task AgentCanChooseABatchSizeButCannotBreakALiveBound()
    {
        string baseline = Example("AgentAllowance/Policy/Budget.zcs");
        string[] locked = ["--all", "--lock", Example("AgentAllowance/contracts.lock.json")];
        string policy = File.ReadAllText(baseline);
        string patch = FilePath("Budget.zcs");
        File.WriteAllText(patch, policy.Replace("Math.Min(slots, queue.Length - start)",
            "slots == 0 || start == queue.Length ? 0 : 1"));
        await Run(0, ["verify", patch, "--il", .. locked]);
        Execution changed = await Run(1, ["compare", baseline, patch, "--json", .. locked]);
        Assert.Contains("ZPH4002", changed.Output);
        Assert.Contains("AgentAllowance.Budget.Take(", changed.Output);

        File.WriteAllText(patch, policy.Replace("left -= spent;", "left += spent;"));
        Execution broken = await Run(1, ["verify", patch, "--json", .. locked]);
        JsonElement issue = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray(),
            d => d.GetProperty("code").GetString() == "ZPH2019");
        JsonElement witness = issue.GetProperty("counterexample");
        int budget = int.Parse(witness.GetProperty("budget").GetString()!);
        int spent = int.Parse(witness.GetProperty("spent").GetString()!);
        Assert.True(spent > 0 && spent <= budget);
        Assert.Equal(budget + spent, int.Parse(witness.GetProperty("$local.left").GetString()!));
        Assert.DoesNotContain("ZPH3001", broken.Output);
    }

    [Fact]
    public async Task IdentifiesTheFirstQuotaViolationUnderTheSameReviewedContract()
    {
        string[] options = ["--all", "--lock", Example("AgentQuotas/contracts.lock.json"), "--target", "linux-x64"];
        string archive = FilePath("quotas.proof.json");
        string certificate = FilePath("quotas.certificate.json");
        await Run(0, ["verify", Example("AgentQuotas"), .. options, "--evidence", archive, "--certificate", certificate]);
        await Run(0, ["replay", Example("AgentQuotas"), .. options, "--evidence", archive, "--certificate", certificate]);
        Execution broken = await Run(1, ["verify", Example("Counterexamples/RefinedBudget.zcs"), .. options, "--json"]);
        JsonElement failure = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2019", failure.GetProperty("code").GetString());
        Assert.True(failure.GetProperty("related").GetProperty("line").GetInt32() <
            failure.GetProperty("location").GetProperty("line").GetInt32());
        JsonElement current = failure.GetProperty("counterexample");
        int budget = int.Parse(current.GetProperty("$local.budget").GetString()!);
        Assert.Equal(budget + 1, int.Parse(current.GetProperty("$local.spent").GetString()!));
    }

    [Fact]
    public async Task ReplaysTheRecursiveCapacityProofWithoutExportingIt()
    {
        string archive = FilePath("capacity.proof.json");
        string[] options = [Example("AgentLemmas"), "--target", "linux-x64", "--all", "--evidence", archive,
            "--lock", Example("AgentLemmas/contracts.lock.json"), "--json"];
        JsonElement result = (await Run(0, ["verify", .. options])).Json;
        Assert.Equal(2, result.GetProperty("nativeSymbols").GetArrayLength());
        Assert.Equal(1, result.GetProperty("statistics").GetProperty("lemmas").GetInt32());
        JsonElement proof = result.GetProperty("methods")[2];
        Assert.True(proof.GetProperty("isLemma").GetBoolean());
        Assert.False(proof.TryGetProperty("cilSha256", out _));
        Assert.All(proof.GetProperty("obligations").EnumerateArray(), o => Assert.Equal("lemma", o.GetProperty("layer").GetString()));
        await Run(0, ["replay", .. options]);
        string source = File.ReadAllText(Example("AgentLemmas/Reservations.zcs"));
        string broken = FilePath("Capacity.zcs");
        File.WriteAllText(broken, source.Replace("prove Capacity(quotes[..^1]);", "prove Capacity(quotes);"));
        Execution rejected = await Run(1, "verify", broken, "--lock", Example("AgentLemmas/contracts.lock.json"), "--json");
        string?[] codes = rejected.Json.GetProperty("diagnostics").EnumerateArray().Select(d => d.GetProperty("code").GetString()).ToArray();
        Assert.Contains("ZPH2010", codes);
        Assert.Equal(2, codes.Count(c => c == "ZPH1008"));
        Assert.DoesNotContain("ZPH3001", codes);
    }

    [Fact]
    public async Task ReplaysTheLockedDispatchPlanAndReportsEachFieldOfADeniedCall()
    {
        string[] options = [Example("AgentDecisions/Policy"), "--lock", Example("AgentDecisions/contracts.lock.json"),
            "--il", "--all", "--evidence", FilePath("decisions.json")];
        await Run(0, ["verify", .. options]);
        await Run(0, ["replay", .. options]);
        Execution denied = await Run(1, "verify", Example("Counterexamples/DeniedCharge.zcs"), "--json");
        JsonElement witness = denied.Json.GetProperty("diagnostics")[0].GetProperty("counterexample");
        Assert.Equal("false", witness.GetProperty("call.Approved").GetString());
        Assert.Equal("false", witness.GetProperty("$result.Run").GetString());
        Assert.NotEqual("0", witness.GetProperty("$result.Charge").GetString());
        Assert.Equal(witness.GetProperty("call.Estimate").GetString(), witness.GetProperty("$result.Charge").GetString());
    }

    [Fact]
    public async Task DispatchRejectsWireProtocolDriftAndAnUnknownVerdict()
    {
        string source = File.ReadAllText(Example("AgentDispatch/Policy/Dispatch.zcs"));
        string candidate = FilePath("Dispatch.zcs");
        File.WriteAllText(candidate, source.Replace("Publish = 4", "Publish = 8"));
        await Run(0, "verify", candidate, "--all", "--il");
        Execution rejected = await Run(1, "verify", candidate, "--all", "--il", "--lock",
            Example("AgentDispatch/contracts.lock.json"), "--json");
        Assert.Contains("ZPH3001", rejected.Output);
        Assert.Contains("Publish = 4", rejected.Output);
        Assert.Contains("Publish = 8", rejected.Output);

        Execution broken = await Run(1, "verify", Example("Counterexamples/UnknownVerdict.zcs"), "--json");
        JsonElement diagnostic = Assert.Single(broken.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH2001", diagnostic.GetProperty("code").GetString());
        JsonElement witness = diagnostic.GetProperty("counterexample");
        Assert.DoesNotContain(witness.GetProperty("status").GetString(), new[] { "-1", "1" });
        Assert.Equal("true", witness.GetProperty("$result").GetString());
    }

    [Fact]
    public async Task ReplaysQuantifiedEquivalencesForEventFraming()
    {
        string archive = FilePath("events.proof.json");
        string[] arguments = [Example("AgentEvents"), "--all", "--target", "linux-x64", "--evidence", archive];
        await Run(0, ["verify", .. arguments]);
        await Run(0, ["replay", .. arguments]);
    }

    [Fact]
    public async Task ReplaysQuantifiedBufferProofs()
    {
        string archive = FilePath("buffers.proof.json");
        await Run(0, "verify", Example("Buffers"), "--all", "--evidence", archive);
        byte[] first = File.ReadAllBytes(archive);
        await Run(0, "verify", Example("Buffers"), "--all", "--evidence", archive);
        Assert.True(first.SequenceEqual(File.ReadAllBytes(archive)), "Repeated buffer extraction must be deterministic.");
        await Run(0, "replay", Example("Buffers"), "--all", "--evidence", archive);
    }

    [Fact]
    public async Task EveryBrokenExampleProducesItsIntendedDiagnostic()
    {
        string folder = Example("Counterexamples");
        Execution run = await Run(1, "verify", folder, "--json");
        JsonElement[] errors = run.Json.GetProperty("diagnostics").EnumerateArray().ToArray();
        string[] files = Directory.GetFiles(folder, "*.zcs");
        Assert.Equal(files.Length, errors.Length);
        foreach (string file in files)
        {
            string code = File.ReadLines(file).First().Split(' ').Last();
            JsonElement error = Assert.Single(errors, e =>
                Path.GetFileName(e.GetProperty("location").GetProperty("path").GetString()) == Path.GetFileName(file));
            Assert.Equal(code, error.GetProperty("code").GetString());
            Assert.True(error.GetProperty("location").GetProperty("line").GetInt32() > 0);
            await Run(0, "explain", code);
        }
    }

    [Fact]
    public async Task AuditsExceptionalWritesAndComparesBehaviorBeyondTheLockedPromises()
    {
        string reference = Example("AgentAudit/Reference.zcs");
        string lost = Example("AgentAudit/LostCount.zcs");
        string[] locked = ["--lock", Example("AgentAudit/contracts.lock.json"), "--all"];
        string[] arguments = [reference, .. locked, "--il", "--evidence", FilePath("stage.json"),
            "--certificate", FilePath("stage.cert.json")];
        await Run(0, ["verify", .. arguments]);
        await Run(0, ["replay", .. arguments]);
        await Run(0, ["verify", lost, .. locked, "--il"]);
        var moved = await Run(1, ["compare", reference, lost, .. locked, "--json"]);
        var diagnostic = Assert.Single(moved.Json.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal("ZPH4002", diagnostic.GetProperty("code").GetString());
        var witness = diagnostic.GetProperty("counterexample");
        Assert.Equal("record", witness.GetProperty("$buffer").GetString());
        Assert.Equal("2", witness.GetProperty("$index").GetString());
        Assert.Equal(witness.GetProperty("files").GetString(), witness.GetProperty("$sourceElement").GetString());
        Assert.Equal(witness.GetProperty("record[2]").GetString(), witness.GetProperty("$cilElement").GetString());

        string path = FilePath("Stage.zcs");
        File.WriteAllText(path, File.ReadAllText(reference).Replace("record[1] == -1", "record[1] < 0"));
        await Run(0, ["verify", path, "--il"]);
        var weak = await Run(1, ["refine", reference, path, .. locked, "--json", "--il"]);
        Assert.Contains("ZPH3004", weak.Output);
    }

    [Fact]
    public async Task ContractPreservingRefactorsStillHaveToHonorTies()
    {
        string reference = Example("AgentRefactor/Reference.zcs");
        string changed = Example("AgentRefactor/ChangedTie.zcs");
        string equivalent = Example("AgentRefactor/Equivalent.zcs");
        await Run(0, "verify", changed, "--il");
        Execution run = await Run(1, "compare", reference, changed, "--json");
        JsonElement error = run.Json.GetProperty("diagnostics")[0];
        Assert.Equal("ZPH4002", error.GetProperty("code").GetString());
        JsonElement inputs = error.GetProperty("counterexample");
        Assert.Equal(inputs.GetProperty("queuedA").GetString(), inputs.GetProperty("queuedB").GetString());
        Assert.Equal("0", inputs.GetProperty("$source").GetString());
        Assert.Equal("1", inputs.GetProperty("$cil").GetString());
        Execution accepted = await Run(0, "compare", reference, equivalent, "--all", "--json");
        Assert.Equal("equivalence", accepted.Json.GetProperty("target").GetString());
    }

    [Fact]
    public async Task IdentifiesChangedBytesDespiteAnUnchangedReturnValue()
    {
        string reference = Example("AgentBufferReview/Reference.zcs");
        string changed = Example("AgentBufferReview/ChangedMarker.zcs");
        string equivalent = Example("AgentBufferReview/SkipUnchanged.zcs");
        await Run(0, "verify", changed, "--all", "--il");
        Execution run = await Run(1, "compare", reference, changed, "--all", "--json");
        JsonElement error = run.Json.GetProperty("diagnostics")[0];
        Assert.Equal("ZPH4002", error.GetProperty("code").GetString());
        JsonElement witness = error.GetProperty("counterexample");
        Assert.Equal("message", witness.GetProperty("$buffer").GetString());
        Assert.Equal("42", witness.GetProperty("$sourceElement").GetString());
        Assert.Equal("63", witness.GetProperty("$cilElement").GetString());
        int count = int.Parse(witness.GetProperty("count").GetString()!);
        Assert.InRange(int.Parse(witness.GetProperty("$index").GetString()!), 0, count - 1);
        await Run(0, "compare", reference, equivalent, "--all");
        await Run(0, "compare", reference, Example("AgentBufferReview/Fill.zcs"), "--all", "--checked");
    }

    [Fact]
    public async Task IdentifiesAChangedMarkerInABackwardTraversal()
    {
        string baseline = Example("AgentBufferReview/Reference.zcs");
        string review = Example("AgentBufferReview/contracts.lock.json");
        string candidate = FilePath("Reverse.zcs");
        string source = File.ReadAllText(Example("AgentBufferReview/Reverse.zcs"));
        File.WriteAllText(candidate, source.Replace("'*'", "'#'", StringComparison.Ordinal));

        string[] args = [candidate, "--all", "--checked", "--lock", review];
        await Run(0, ["verify", .. args, "--il"]);
        Execution run = await Run(1, ["compare", baseline, .. args, "--format", "agent"]);
        JsonElement error = run.Json.GetProperty("diagnostics")[0];
        Assert.Equal("ZPH4002", error.GetProperty("code").GetString());
        JsonElement witness = error.GetProperty("counterexample");
        Assert.Equal("message", witness.GetProperty("$buffer").GetString());
        Assert.Equal("42", witness.GetProperty("$sourceElement").GetString());
        Assert.Equal("35", witness.GetProperty("$candidateElement").GetString());
        Assert.Equal(witness.GetProperty("$source").GetString(), witness.GetProperty("$candidate").GetString());
    }

    [Fact]
    public async Task AgentCanRepairWithoutChangingTheReviewedSpecification()
    {
        string baseline = Example("AgentWorkflow/contracts.lock.json");
        string original = Example("AgentWorkflow/Baseline.zcs");
        string repaired = Example("AgentWorkflow/Repair.zcs");
        string bad = Example("AgentWorkflow/Regression.zcs");
        string drift = Example("AgentWorkflow/Weakened.zcs");
        await Run(0, "verify", original, "--lock", baseline, "--il");
        Execution regression = await Run(1, "verify", bad, "--lock", baseline, "--json");
        JsonElement failure = regression.Json.GetProperty("diagnostics")[0];
        Assert.Equal("ZPH2001", failure.GetProperty("code").GetString());
        JsonElement witness = failure.GetProperty("counterexample");
        int budget = int.Parse(witness.GetProperty("budget").GetString()!);
        int spent = int.Parse(witness.GetProperty("spent").GetString()!);
        int request = int.Parse(witness.GetProperty("requested").GetString()!);
        Assert.InRange(spent, 0, budget);
        Assert.InRange(request, 0, int.MaxValue);
        Assert.True(unchecked(spent + request) <= budget && request > budget - spent);
        await Run(0, "verify", drift);
        Execution weakened = await Run(1, "verify", drift, "--lock", baseline);
        Assert.Contains("ZPH3001", weakened.Output);
        Assert.Contains("- global::Zephyr.Contract.Ensures", weakened.Output);
        Execution sarif = await Run(1, "verify", drift, "--lock", baseline, "--format", "sarif");
        JsonElement edit = sarif.Json.GetProperty("runs")[0].GetProperty("results")[0].GetProperty("properties")
            .GetProperty("contractChange");
        Assert.Equal("clauses", edit.GetProperty("kind").GetString());
        Assert.Equal(9, edit.GetProperty("clauseOffset").GetInt32());
        Assert.Equal(2, edit.GetProperty("removed").GetArrayLength());
        Assert.Empty(edit.GetProperty("added").EnumerateArray());
        await Run(0, "verify", repaired, "--lock", baseline, "--il");
        await Run(0, "compare", original, repaired, "--lock", baseline);
        Assert.Contains("ZPH3001", (await Run(1, "compare", original, drift)).Output);
    }
}
