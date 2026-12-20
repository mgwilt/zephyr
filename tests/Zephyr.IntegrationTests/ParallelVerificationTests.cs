using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Zephyr.IntegrationTests;

public sealed class ParallelVerificationTests : CliFixture
{
    [Theory]
    [InlineData("osx-arm64")]
    [InlineData("linux-arm64")]
    [InlineData("linux-x64")]
    public async Task SchedulingDoesNotAffectBytesEvidenceOrReplay(string target)
    {
        string binary = FilePath("policy.o");
        string bindings = FilePath("policy.g.cs");
        string evidence = FilePath("evidence.json");
        string certificate = FilePath("certificate.json");
        string[] inputs = [Example("AgentRules"), "--target", target, "--all", "--bindings", bindings,
            "--lock", Example("AgentRules/contracts.lock.json"), "--evidence", evidence, "--certificate", certificate, "--json"];
        string[] paths = [binary, bindings, Path.ChangeExtension(binary, ".h"), evidence, certificate];
        Execution serial = await Run(0, ["native", .. inputs, "-o", binary, "--jobs", "1"]);
        byte[][] expected = paths.Select(File.ReadAllBytes).ToArray();

        Execution parallel = await Run(0, ["native", .. inputs, "-o", binary, "--jobs", "4"]);
        Assert.Equal(serial.Output, parallel.Output);
        for (int i = 0; i < paths.Length; i++)
        {
            Assert.True(expected[i].AsSpan().SequenceEqual(File.ReadAllBytes(paths[i])), paths[i]);
        }

        await Run(0, ["replay", .. inputs, "--binary", binary, "--jobs", "2"]);
    }

    [Fact]
    public async Task CallerFailuresStayInDeclarationOrder()
    {
        string path = FilePath("Broken.zcs");
        File.WriteAllText(path, """
            static class Broken
            {
                static verified int Caller(int x) ensures result == x; => BrokenFirst(x);
                static verified int BrokenFirst(int x) ensures result == x; => x + 1;
                static verified int BrokenSecond(int y) ensures result < y; => y;
                static verified int Valid(int x) ensures result >= x; => x;
            }
            """);
        string[] inputs = ["verify", path, "--all", "--json", "--jobs"];
        Execution serial = await Run(1, [.. inputs, "1"]);
        Assert.Contains("ZPH1008", serial.Output);
        Assert.Contains("ZPH2001", serial.Output);
        for (int count = 2; count <= 4; count++)
        {
            Assert.Equal(serial.Output, (await Run(1, [.. inputs, count.ToString()])).Output);
        }

        await Run(2, [.. inputs, "0"]);
        await Run(2, [.. inputs, "2", "--jobs", "1"]);
    }
}
