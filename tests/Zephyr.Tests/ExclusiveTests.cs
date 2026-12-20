using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class ExclusiveTests : VerificationTest
{
    private delegate void Copy(ReadOnlySpan<int> source, Span<int> destination);

    [Fact]
    public void CheckedBoundaryRejectsOverlapBeforeAnyWrite()
    {
        const string Code = """
            using System;
            using Zephyr;

            public static partial class Operations
            {
                [CheckedEntryPoint]
                private static verified void Copy(ReadOnlySpan<int> source, exclusive scoped Span<int> destination)
                    requires !source.IsEmpty && !destination.IsEmpty;
                    ensures destination[0] == old(source[0]);
                {
                    destination[0] = source[0];
                }
            }
            """;
        var input = ZephyrCompilation.Create([SourceDocument.Parse("copy.zcs", Code)]);
        VerificationResult result = new ZephyrVerifier().Verify(input);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Contains("Exclusive(destination)", result.Methods.Single().Contracts);
        using var stream = new MemoryStream();
        Assert.True(input.Compilation.Emit(stream).Success);
        var copy = Assembly.Load(stream.ToArray()).GetType("Operations")!.GetMethod("CopyChecked")!.CreateDelegate<Copy>();
        int[] data = [12, 9, 1];
        Assert.Throws<ArgumentException>(() => copy(data.AsSpan(0, 2), data.AsSpan(1)));
        Assert.Equal(new[] { 12, 9, 1 }, data);
        copy(data.AsSpan(0, 1), data.AsSpan(1));
        Assert.Equal(new[] { 12, 12, 1 }, data);
    }

    [Fact]
    public void RejectsOrdinaryCSharpOverlap() =>
        Fail("ZPH2013", """
            [Verified] static void Set([Exclusive] Span<int> destination, ReadOnlySpan<int> input)
            {
                Requires(!destination.IsEmpty && !input.IsEmpty);
                destination[0] = input[0];
            }
            [Verified] static void F(Span<int> data)
            {
                Requires(!data.IsEmpty);
                Modifies(data);
                Set(data, data);
            }
            """);

    [Theory]
    [InlineData("ZPH1001", "static void F([Exclusive] Span<int> x) { }")]
    [InlineData("ZPH2011", "[Verified] static void F([Exclusive] int x) { }")]
    [InlineData("ZPH2011", "[Verified] static void F([Exclusive] ReadOnlySpan<int> x) { }")]
    [InlineData("ZPH2011", "[Verified, Pure] static void F([Exclusive] Span<int> x) { }")]
    [InlineData("ZPH1002", "[Verified] static void F([Exclusive] Span<int> x, Span<byte> y) { }")]
    public void RejectsUnsupportedPermission(string code, string method) => Fail(code, method);

    [Fact]
    public void ThrowsClauseIsCheckedOnBothNormalAndExceptionalExits()
    {
        const string Code = """
            static verified int Capacity(int n)
                throws ArgumentOutOfRangeException when n < 0;
                ensures result >= 0;
            {
                if (n < 0) throw new ArgumentOutOfRangeException();
                return n;
            }
            """;
        Pass(Code, dialect: true);
        Fail("ZPH2012", Code.Replace("if (n < 0)", "if (n <= 0)"), dialect: true);
    }
}
