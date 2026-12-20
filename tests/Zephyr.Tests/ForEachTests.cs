using System;
using System.Linq;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class ForEachTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    [Theory]
    [InlineData("ReadOnlySpan<int>")]
    [InlineData("Span<int>")]
    [InlineData("int[]")]
    public void InfersThePrefixForAnEarlySearch(string type)
    {
        string nonNull = type == "int[]" ? "requires data != null;" : "";
        VerificationResult result = Pass($$"""
            [Total, Pure, NoAlloc]
            static verified bool Contains({{type}} data, int key)
                {{nonNull}}
                ensures result != ForAll(data, n => n != key);
            {
                foreach (var value in data)
                {
                    if (value == key) return true;
                }

                return false;
            }
            """, dialect: true, s_il);
        Assert.Contains(result.Methods[0].Obligations, o => o.Description.Contains("inferred foreach prefix"));
    }

    [Theory]
    [InlineData(NativeTarget.MacOSArm64)]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void ChecksAHiddenCounterOnEveryPath(NativeTarget target)
    {
        VerificationResult result = Pass("""
            [Total, NoAlloc, Pure]
            static verified int Count(ReadOnlySpan<byte> source)
                ensures result >= 0 && result <= source.Length;
            {
                int count = 0;
                foreach (byte value in source)
                {
                    invariant count >= 0 && count <= iteration();
                    assert value == source[iteration()];
                    if (value == 0) continue;
                    count = checked(count + 1);
                }
                return count;
            }
            """, dialect: true, new VerificationOptions { NativeTarget = target });
        Assert.NotNull(result.NativeObject);
        Assert.Contains(result.Methods[0].Obligations, o => o.Layer == "cil" && o.Description.Contains("loop entry"));
        Assert.Contains(result.Methods[0].Obligations, o => o.Kind == "ZPH5002" && o.Description.Contains("after an iteration"));
    }

    [Fact]
    public void EvaluatesTheViewOnceEvenIfTheSliceArgumentChanges()
    {
        Pass("""
            [Total] static verified int Walk(ReadOnlySpan<int> source)
                requires source.Length > 0;
                ensures result == source.Length;
            {
                int start = 1;
                foreach (int item in source[start..])
                {
                    invariant start == iteration() + 1;
                    assert item == source[start];
                    start++;
                }
                return start;
            }
            """, dialect: true, s_il);
    }

    [Fact]
    public void OrdinaryCSharpSupportsNestedEnumerationAndRestoresTheOuterCounter()
    {
        Pass("""
            [Verified, Total] static void Walk(ReadOnlySpan<int> a, ReadOnlySpan<int> b)
            {
                foreach (int x in a)
                {
                    int saved = x;
                    foreach (int y in b)
                    {
                        Assert(y == b[Iteration()]);
                    }
                    Assert(saved == a[Iteration()]);
                }
            }
            """);
    }

    [Fact]
    public void ReadsTheCurrentStoreForEveryElement()
    {
        const string source = """
            static verified void Visit(Span<int> values)
                requires values.Length == 2;
                modifies values[1..];
            {
                foreach (var item in values)
                {
                    assert item == values[iteration()];
                    values[1] = 0;
                }
            }
            """;
        Pass(source, dialect: true, s_il);
        VerificationDiagnostic failure = Fail("ZPH2008",
            source.Replace("values[iteration()]", "old(values)[iteration()]"), dialect: true);
        Assert.Contains(failure.Counterexample!, pair => pair.Key.StartsWith("$iteration@") && pair.Value == "1");
    }

    [Theory]
    [InlineData("ZPH2006", "int[] data", "foreach (int x in data) { }")]
    [InlineData("ZPH1002", "Span<int> data", "foreach (ref int x in data) { x = 1; }")]
    [InlineData("ZPH1002", "ReadOnlySpan<int> data", "foreach (short x in data) { }")]
    [InlineData("ZPH1003", "Span<int> data", "assert iteration() == 0;")]
    [InlineData("ZPH1003", "Span<int> data", "foreach (var x in data) { invariant x == 1; }")]
    [InlineData("ZPH1003", "Span<int> data", "foreach (var x in data) { int n = Iteration(); }")]
    [InlineData("ZPH2009", "Span<int> data", "foreach (var x in data) { invariant iteration() < data.Length; }")]
    [InlineData("ZPH2015", "", "Span<int> data = stackalloc int[1]; foreach (int i in data) { }")]
    public void RejectsInvalidLoopsAndGhostExpressions(string code, string argument, string body) =>
        Fail(code, $"static verified void F({argument}) {{ {body} }}", dialect: true);

    [Fact]
    public void RejectsACapturedCollectionOrElementChangeInCil()
    {
        const string code = """
            using System;
            public static class Review
            {
                public static verified bool Any(ReadOnlySpan<int> data, ReadOnlySpan<int> other)
                {
                    foreach (int value in data)
                    {
                        if (value > 0) return true;
                    }
                    return false;
                }
            }
            """;
        static ZephyrCompilation Compile(string program) =>
            ZephyrCompilation.Create([SourceDocument.Parse("review.zcs", program)]);
        var verifier = new ZephyrVerifier();
        ZephyrCompilation input = Compile(code);
        Assert.True(verifier.Verify(input, s_il).Success);
        foreach (string mutation in new[] { code.Replace("in data)", "in other)"), code.Replace("> 0", ">= 0") })
        {
            var other = verifier.Verify(Compile(mutation), s_il);
            Assert.True(other.Success);
            VerificationDiagnostic failure = Assert.Single(verifier.VerifyImage(input, other.VerifiedImage).Diagnostics);
            Assert.Equal("ZPH4002", failure.Code);
        }
    }
}
