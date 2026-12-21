using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace Zephyr.IntegrationTests;

public sealed class NativeCliTests : CliFixture
{
    [Fact]
    public async Task CertifiesThePackedQueueAcrossTheLoopAndPreview()
    {
        // The local declared after the loop has a lower CIL slot than
        // the loop counter. Only the counter is live at the guard.
        string binary = FilePath("queue.o");
        string[] options = [Example("Native/WorkQueue.zcs"), "--target", "linux-x64", "--checked", "--all",
            "--bindings", FilePath("Queue.g.cs"), "--evidence", FilePath("queue.json"),
            "--certificate", FilePath("queue.cert.json"), .. ProofTimeout];
        await Run(0, ["native", .. options, "-o", binary]);
        Assert.Contains("int32_t zephyr_Native_WorkQueue_Preview(", File.ReadAllText(FilePath("queue.h")));
        await Run(0, ["replay", .. options, "--binary", binary]);
    }

    [Fact]
    public async Task CertifiesUnalignedFieldsAndTheLoopOverTheReviewedPatch()
    {
        string binary = FilePath("patch.o");
        string[] options = [Example("AgentEnvelope/Policy"), "--target", "linux-x64", "--checked", "--all",
            "--lock", Example("AgentEnvelope/contracts.lock.json"), "--bindings", FilePath("Patch.g.cs"),
            "--evidence", FilePath("patch.json"), "--certificate", FilePath("patch.cert.json")];
        await Run(0, ["native", .. options, "-o", binary]);
        Assert.Contains("uint64_t zephyr_AgentEnvelope_Patch_Acknowledged(const uint8_t *arg0, int32_t arg0_length);",
            File.ReadAllText(FilePath("patch.h")));
        await Run(0, ["replay", .. options, "--binary", binary]);
    }

    [Fact]
    public async Task LeaseGenerationsSurviveNestedCallsAndProofErasure()
    {
        string binary = FilePath("work.o");
        string bindings = FilePath("Work.g.cs");
        string[] options = [Example("AgentLeases/Policy"), "--target", "linux-x64", "--all", "--checked",
            "--lock", Example("AgentLeases/contracts.lock.json"), "--bindings", bindings,
            "--evidence", FilePath("work.json"), "--certificate", FilePath("work.cert.json")];
        await Run(0, ["native", .. options, "-o", binary]);
        string header = File.ReadAllText(FilePath("work.h"));
        Assert.Contains("result.item1 = Owner, result.item2 = Generation, result.item3 = Attempts", header);
        Assert.Contains("int64_t item1; uint32_t item2; uint16_t item3; uint8_t item4; bool item5;", header);
        Assert.DoesNotContain("RejectLateSuccess", header);
        string wrapper = File.ReadAllText(bindings);
        Assert.Contains("public readonly record struct @AgentLeases_Lease(long @Owner, uint @Generation", wrapper);
        Assert.Contains("if (!(@AgentLeases_Work_Valid(arg0)))", wrapper);
        Assert.Contains("arg3 && @AgentLeases_Work_Owns(arg0, arg1, arg2)", wrapper);
        Assert.DoesNotContain("RejectLateSuccess", wrapper);
        await Run(0, ["replay", .. options, "--binary", binary]);
    }

    [Theory]
    [InlineData("osx-arm64")]
    [InlineData("linux-arm64")]
    [InlineData("linux-x64")]
    public async Task RefinedParametersKeepTheirBoundaryGuardsAndUseTheIntegerAbi(string target)
    {
        string binary = FilePath("allowance.o");
        string bindings = FilePath("Allowance.g.cs");
        string[] options = [Example("AgentAllowance/Policy"), "--target", target, "--all",
            "--lock", Example("AgentAllowance/contracts.lock.json"), "--bindings", bindings,
            "--evidence", FilePath("allowance.json"), "--certificate", FilePath("allowance.cert.json")];
        await Run(0, ["native", .. options, "-o", binary]);
        string header = File.ReadAllText(FilePath("allowance.h"));
        Assert.Contains("int32_t zephyr_AgentAllowance_Budget_Grant(int32_t arg0, int32_t arg1, int32_t arg2);", header);
        string wrapper = File.ReadAllText(bindings);
        Assert.Contains("if (!(@AgentAllowance_Budget_Tokens(arg2)))", wrapper);
        Assert.Contains("if (!(@AgentAllowance_Budget_Within(arg1, arg0)))", wrapper);
        Assert.Contains("if (!(@AgentAllowance_Budget_Within(arg1, (arg0).Length)))", wrapper);
        await Run(0, ["replay", .. options, "--binary", binary]);
    }

    [Theory]
    [InlineData("osx-arm64")]
    [InlineData("linux-arm64")]
    [InlineData("linux-x64")]
    public async Task DispatchPreservesEnumWidthsInTheHeaderBindingsAndCertificate(string target)
    {
        string binary = FilePath("dispatch.o");
        string bindings = FilePath("Dispatch.g.cs");
        string[] options = [Example("AgentDispatch/Policy"), "--target", target, "--all", "--checked",
            "--lock", Example("AgentDispatch/contracts.lock.json"), "--bindings", bindings,
            "--evidence", FilePath("dispatch.json"), "--certificate", FilePath("dispatch.cert.json")];
        await Run(0, ["native", .. options, "-o", binary]);
        string header = File.ReadAllText(FilePath("dispatch.h"));
        Assert.Contains("enum AgentDispatch.Verdict : sbyte { Allow = 1, Deny = -1, Review = 2 }", header);
        Assert.Contains("int8_t zephyr_AgentDispatch_Dispatch_Decide(int16_t arg0, uint8_t arg1);", header);
        string wrapper = File.ReadAllText(bindings);
        Assert.Contains("[global::System.FlagsAttribute]", wrapper);
        Assert.Contains("public enum @AgentDispatch_Permission : byte", wrapper);
        Assert.Contains("@Deny = unchecked((sbyte)0xFFFFFFFFFFFFFFFFUL)", wrapper);
        Assert.Contains("NativeEnums.@AgentDispatch_Verdict @Status, bool @AutoRun", wrapper);
        Assert.Contains("fixed (global::Zephyr.Generated.NativeEnums.@AgentDispatch_Verdict* pointer0", wrapper);
        await Run(0, ["replay", .. options, "--binary", binary]);
        File.WriteAllText(bindings, wrapper.Replace("0xFFFFFFFFFFFFFFFFUL", "0x1UL"));
        var rejected = await Run(1, ["replay", .. options, "--binary", binary, "--json"]);
        Assert.Contains("ZPH5005", rejected.Output);
    }

    [Fact]
    public async Task InlinedPlannerKeepsGuardsAndReplaysWithTheSameContractLock()
    {
        string binary = FilePath("plan.o");
        string archive = FilePath("plan.json");
        string bindings = FilePath("Plan.g.cs");
        string[] arguments = [Example("AgentDecisions/Policy"), "--target", "linux-x64", "--all",
            "--lock", Example("AgentDecisions/contracts.lock.json"), "--bindings", bindings, "--evidence", archive];
        await Run(0, ["native", .. arguments, "-o", binary, "--jobs", "1"]);
        string header = File.ReadAllText(FilePath("plan.h"));
        Assert.Contains("arg0_item1 = pool.Tokens, arg0_item2 = pool.Slots", header);
        Assert.Contains("result.item1 = Run, result.item2 = Charge, result.item3 = Tokens, result.item4 = Slots", header);
        Assert.Contains("struct zephyr_AgentDecisions_Planner_Prefix_result { int32_t item1; int32_t item2; int32_t item3; };", header);
        string generated = File.ReadAllText(bindings);
        Assert.Contains("public static (bool Run, int Charge, int Tokens, int Slots) @AgentDecisions_Planner_Reserve", generated);
        Assert.Contains("((arg0).Item1 >= 0)", generated);
        Assert.Contains("byte arg1Item1, int arg1Item2", generated);
        Assert.Contains("return (result.Item1 != 0, result.Item2, result.Item3, result.Item4);", generated);

        // Inlining a conditional helper in a quantified loop used to duplicate
        // the entire caller path under every returned field. It could make the
        // compiler select a different arithmetic query on a subsequent run.
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(archive));
        int checks = 0;
        foreach (JsonElement method in document.RootElement.GetProperty("methods").EnumerateArray())
        {
            foreach (JsonElement goal in method.GetProperty("obligations").EnumerateArray())
            {
                if (goal.GetProperty("layer").GetString() == "expanded-source" &&
                    goal.GetProperty("kind").GetString() == "ZPH2003")
                {
                    checks++;
                    Assert.DoesNotContain("forall", goal.GetProperty("query").GetString());
                }
            }
        }

        Assert.True(checks > 0);
        await Run(0, ["replay", .. arguments, "--binary", binary, "--jobs", "4"]);
    }

    [Theory]
    [InlineData("osx-arm64")]
    [InlineData("linux-arm64")]
    [InlineData("linux-x64")]
    public async Task CertifiesMixedWidthTuplesAcrossTheAbi(string target)
    {
        string binary = FilePath("stamp.o");
        string bindings = FilePath("Stamp.g.cs");
        string[] arguments = [Example("NativeTuples"), "--target", target, "--all", "--bindings", bindings,
            "--evidence", FilePath("stamp.json"), "--certificate", FilePath("stamp.cert.json")];
        await Run(0, ["native", .. arguments, "-o", binary]);
        string wrappers = File.ReadAllText(bindings);
        Assert.Contains("[StructLayout(LayoutKind.Sequential)]", wrappers);
        Assert.Contains("public ushort Item3;", wrappers);
        Assert.Contains("public long Item5;", wrappers);
        Assert.Contains("(char)result.Item3", wrappers);
        Assert.Contains("char Channel, uint Revision, long Tick)", wrappers);
        Assert.Contains("bool item1; int8_t item2; uint16_t item3; uint32_t item4; int64_t item5;",
            File.ReadAllText(FilePath("stamp.h")));
        await Run(0, ["replay", .. arguments, "--binary", binary]);
    }

    [Theory]
    [InlineData("linux-arm64")]
    [InlineData("linux-x64")]
    [InlineData("osx-arm64")]
    public async Task EmitsChecksAndReplaysTheExactObject(string target)
    {
        string source = Example("Native");
        string binary = FilePath("policy.o");
        string archive = FilePath("native.json");
        Execution run = await Run(0, "native", source, "--target", target, "-o", binary, "--evidence", archive, "--json");
        Assert.Equal(target == "linux-x64" ? "csharp+cil+x64" : "csharp+cil+arm64", run.Json.GetProperty("target").GetString());
        Assert.Equal(7, run.Json.GetProperty("nativeSymbols").GetArrayLength());
        string header = File.ReadAllText(FilePath("policy.h"));
        Assert.Contains("zephyr_Native_Admission_Reserve", header);
        Assert.Contains("zephyr_Native_Admission_RetryDelayMs", header);
        Assert.Contains("zephyr_Native_WorkQueue_Preview", header);
        await Run(0, "verify", source, "--target", target, "--binary", binary);
        await Run(0, "replay", source, "--target", target, "--binary", binary, "--evidence", archive);
        JsonElement symbol = run.Json.GetProperty("nativeSymbols")[0];
        byte[] bytes = File.ReadAllBytes(binary);
        bytes[symbol.GetProperty("offset").GetInt32()] ^= 1;
        File.WriteAllBytes(binary, bytes);
        Execution changed = await Run(1, "replay", source, "--target", target, "--binary", binary, "--evidence", archive);
        Assert.Contains("ZPH5003", changed.Output);
    }

    [Fact]
    public async Task BindingChangesInvalidateTheEvidence()
    {
        string input = Example("NativeBuffers/Records.zcs");
        string binary = FilePath("records.o");
        string proof = FilePath("records.proof.json");
        string bindings = FilePath("Records.g.cs");
        string[] arguments = [input, "--target", "linux-arm64", "--binary", binary, "--evidence", proof];
        await Run(0, "native", input, "--target", "linux-arm64", "-o", binary, "--bindings", bindings, "--evidence", proof);
        string generated = File.ReadAllText(bindings);
        Assert.Contains("LibraryImport(\"records\"", generated);
        Assert.Contains("fixed (short* pointer0 = arg0)", generated);
        await Run(0, ["replay", .. arguments, "--bindings", bindings]);
        Assert.Contains("ZPH3002", (await Run(1, ["replay", .. arguments])).Output);

        File.WriteAllText(bindings, generated.Replace("arg1 >= 0", "true", System.StringComparison.Ordinal));
        Assert.Contains("ZPH5005", (await Run(1, ["replay", .. arguments, "--bindings", bindings])).Output);
        await Run(0, "native", input, "--target", "linux-arm64", "-o", binary, "--bindings", bindings);
        Assert.Equal(generated, File.ReadAllText(bindings));
    }

    [Fact]
    public async Task ManagedOutputsMustBeDedicatedGeneratedFiles()
    {
        string input = Example("Native/Admission.zcs");
        string binary = FilePath("admission.o");
        string bindings = FilePath("Bindings.g.cs");
        File.WriteAllText(bindings, "class Mine {}");
        await Run(2, "native", input, "-o", binary, "--bindings", FilePath("admission.cs"));
        Execution proposed = await Run(2, "native", input, "-o", binary, "--bindings", bindings);
        Assert.Contains("Refusing to overwrite", proposed.Error);
        Assert.Equal("class Mine {}", File.ReadAllText(bindings));
        Assert.False(File.Exists(binary));
    }

    [Fact]
    public async Task BindingGenerationFailsClosedForIndexedPreconditions()
    {
        string input = FilePath("Reset.zcs");
        string binary = FilePath("reset.o");
        string bindings = FilePath("Reset.g.cs");
        File.WriteAllText(input, """
            using System;
            using static Zephyr.Contract;
            static class Reset
            {
                static verified bool Empty(ReadOnlySpan<byte> block)
                    requires ForAll(block, (i, x) => i != 0 || x == 0);
                    ensures result;
                    => true;
            }
            """);
        Execution result = await Run(1, "native", input, "-o", binary, "--bindings", bindings);
        Assert.Contains("ZPH5004", result.Output);
        Assert.False(File.Exists(bindings));
        Assert.False(File.Exists(binary));
        await Run(0, "native", input, "-o", binary);
    }

    [Fact]
    public async Task ReplaysAnInlinedInventoryCall()
    {
        string source = Example("ServiceKernels/Inventory.zcs");
        string binary = FilePath("inventory.o");
        string archive = FilePath("inventory.json");
        await Run(0, "native", source, "--target", "linux-x64", "-o", binary, "--evidence", archive);
        Assert.Contains("zephyr_ServiceKernels_Inventory_TryReserve",
            File.ReadAllText(Path.ChangeExtension(binary, ".h")));
        await Run(0, "replay", source, "--target", "linux-x64", "--binary", binary, "--evidence", archive);
    }

    [Fact]
    public async Task RefusesAnUnsupportedCallWithoutLeavingNewArtifacts()
    {
        string input = FilePath("Inventory.zcs");
        File.WriteAllText(input, File.ReadAllText(Example("ServiceKernels/Inventory.zcs"))
            .Replace("[Total, NoAlloc, Pure]", "[Pure]", System.StringComparison.Ordinal));
        string binary = FilePath("no.o");
        Execution rejected = await Run(1, "native", input, "-o", binary);
        Assert.Contains("ZPH5001", rejected.Output);
        Assert.False(File.Exists(binary));
        Assert.False(File.Exists(Path.ChangeExtension(binary, ".h")));
    }
}
