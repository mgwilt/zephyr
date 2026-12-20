using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class CilLoopTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    [Fact]
    public void ChecksInitialConditionsAndBothBackEdges()
    {
        var result = Pass("""
            [Total] static verified int Finish(int start, int end)
                requires start >= 0 && start <= end;
                ensures result == end;
            {
                int i = start;
                while (i < end)
                {
                    invariant i >= 0 && i <= end;
                    decreases end - i;
                    if (end - i >= 10)
                    {
                        i += 10;
                        continue;
                    }
                    i++;
                }
                return i;
            }
            """, dialect: true, options: s_il);
        var steps = result.Methods.Single().Obligations.Where(o => o.Layer == "cil" && o.Kind == "ZPH4002").ToArray();
        Assert.Single(steps, step => step.Description.Contains("loop entry"));
        Assert.Equal(2, steps.Count(step => step.Description.Contains("after an iteration")));
        Assert.Single(steps, step => step.Description.Contains("source result"));
    }

    [Theory]
    [InlineData("int i = 0", "int i = 1", "loop entry")]
    [InlineData("i++", "i += 2", "after an iteration")]
    [InlineData("i < n", "i <= n", "after an iteration")]
    [InlineData("return i;", "return i + 1;", "source result")]
    public void DetectsChangedCodeDespiteWeakPostconditions(string original, string replacement, string expected)
    {
        const string program = """
            public static class C
            {
                public static verified int F(int n)
                    requires n >= 0 && n <= 100;
                    ensures result >= 0;
                {
                    int i = 0;
                    while (i < n)
                    {
                        invariant i >= 0 && i <= n;
                        i++;
                    }
                    return i;
                }
            }
            """;

        var input = Compile(program);
        var verifier = new ZephyrVerifier();
        Assert.True(verifier.Verify(input, s_il).Success);
        var error = Assert.Single(verifier.VerifyImage(input, Emit(program.Replace(original, replacement))).Diagnostics);
        Assert.Equal("ZPH4002", error.Code);
        Assert.Contains(expected, error.Message);
    }

    [Fact]
    public void ReturnsBeforeAndAfterTheLoopUseSeparateSourceStates()
    {
        const string code = """
            public static class Work
            {
                [Zephyr.Total] static verified int Count(int jobs)
                {
                    if (jobs < 0) return -1;
                    int count = 0;
                    while (count < jobs)
                    {
                        invariant count >= 0 && count <= jobs;
                        decreases jobs - count;
                        count++;
                    }
                    return count;
                }
            }
            """;
        var input = Compile(code);
        var verifier = new ZephyrVerifier();
        Assert.True(verifier.Verify(input, s_il).Success);
        foreach (string mutation in new[]
        {
            code.Replace("return -1;", "return 0;"),
            code.Replace("jobs < 0", "jobs <= 0"),
            code.Replace("jobs < 0", "jobs < -1"),
            code.Replace("return count;", "return -1;")
        })
        {
            var error = Assert.Single(verifier.VerifyImage(input, Emit(mutation)).Diagnostics);
            Assert.Equal("ZPH4002", error.Code);
        }
    }

    [Fact]
    public void SupportsAPersistentAccumulatorAndLoopCounter()
    {
        Pass("""
            [Total] static verified int Double(int count)
                requires 0 <= count && count <= int.MaxValue / 2;
                ensures result == 2 * count;
            {
                int total = 0;
                for (int i = 0; i < count; i++)
                {
                    invariant total == 2 * i;
                    total = checked(total + 2);
                }
                return total;
            }
            """, dialect: true, options: s_il);
    }

    [Fact]
    public void ArgumentValuesParticipateInTheInduction()
    {
        Pass("""
            [Total] static verified int Reduce(int n)
                requires n >= 0;
                ensures result == 0;
            {
                while (n > 0)
                {
                    invariant n >= 0;
                    decreases n;
                    n--;
                }
                return n;
            }
            """, dialect: true, options: s_il);
    }

    private static ZephyrCompilation Compile(string text) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Loop.zcs", text)]);

    private static ImmutableArray<byte> Emit(string text)
    {
        using var stream = new MemoryStream();
        Assert.True(Compile(text).Compilation.Emit(stream).Success);
        return ImmutableArray.Create(stream.ToArray());
    }
}
