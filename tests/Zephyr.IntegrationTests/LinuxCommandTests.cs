using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Zephyr.Mcp;

namespace Zephyr.IntegrationTests;

public sealed class LinuxCommandTests : CliFixture
{
    [Theory]
    [InlineData("linux-arm64")]
    [InlineData("linux-x64")]
    public async Task ReplaysTheExecutableAndMatchesAnAgentBuild(string target)
    {
        string path = FilePath("label.elf");
        string evidence = FilePath("label.proof.json");
        string review = Example("AgentLabel/contracts.lock.json");
        string input = Example("AgentLabel/Label.zcs");
        string[] arguments = [input, "--exe", "--target", target, "--lock", review, "--evidence", evidence];
        Execution run = await Run(0, ["native", .. arguments, "-o", path, "--json"]);
        Assert.False(File.Exists(FilePath("label.h")));
        Assert.False(run.Json.TryGetProperty("nativeObjectSha256", out _));
        byte[] image = File.ReadAllBytes(path);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(image)),
            run.Json.GetProperty("nativeExecutableSha256").GetString());
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(File.GetUnixFileMode(path).HasFlag(UnixFileMode.UserExecute));
        }

        JsonElement entry = run.Json.GetProperty("nativeEntryPoint");
        int offset = entry.GetProperty("offset").GetInt32();
        int size = entry.GetProperty("size").GetInt32();
        string digest = Convert.ToHexStringLower(SHA256.HashData(image.AsSpan(offset, size)));
        Assert.Equal(digest, entry.GetProperty("sha256").GetString());
        Assert.Equal("zephyr_AgentLabel_Label_Main", entry.GetProperty("symbol").GetString());
        Assert.Equal(offset + size, run.Json.GetProperty("nativeSymbols")[0].GetProperty("offset").GetInt32());

        using var tools = new VerificationTools();
        var check = await tools.VerifyAsync([new VirtualSource("Label.zcs", File.ReadAllText(input))], default,
            JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(review)), nativeTarget: target, nativeExecutable: true);
        JsonElement response = check.StructuredContent!.Value;
        Assert.True(response.GetProperty("success").GetBoolean());
        Assert.Equal(run.Json.GetProperty("nativeExecutableSha256").GetString(),
            response.GetProperty("nativeExecutableSha256").GetString());
        Assert.Equal(digest, response.GetProperty("nativeEntryPoint").GetProperty("sha256").GetString());

        await Run(0, ["replay", .. arguments, "--binary", path]);
        string archive = File.ReadAllText(evidence);
        File.WriteAllText(evidence, archive.Replace(digest, new string('0', digest.Length), StringComparison.Ordinal));
        var tampered = await Run(1, ["replay", .. arguments, "--binary", path]);
        Assert.Contains("ZPH3002", tampered.Output);
        File.WriteAllText(evidence, archive);
        image[offset] ^= 1;
        File.WriteAllBytes(path, image);
        var changed = await Run(1, ["replay", .. arguments, "--binary", path]);
        Assert.Contains("ZPH5003", changed.Output);
    }

    [Fact]
    public async Task FailsClosedForAnInvalidTargetOrApplication()
    {
        string output = FilePath("label.elf");
        string label = Example("AgentLabel");
        await Run(2, "native", label, "--exe", "--target", "osx-arm64", "-o", output);
        await Run(2, "native", label, "--exe", "--target", "linux-x64", "-o", FilePath("label.o"));
        await Run(2, "native", label, "--exe", "--target", "linux-arm64", "-o", output, "--bindings", FilePath("K.g.cs"));
        var invalid = await Run(1, "native", Example("Native"), "--exe", "--target", "linux-x64", "-o", output);
        Assert.Contains("ZPH5006", invalid.Output);
        Assert.False(File.Exists(output));
    }
}
