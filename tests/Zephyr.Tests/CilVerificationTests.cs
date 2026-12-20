using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class CilVerificationTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    [Fact]
    public void ChecksTheActualEmittedBytes()
    {
        VerificationResult result = Pass("""
            [Total, Pure, NoAlloc]
            static verified int Min(int a, int b)
                ensures result <= a && result <= b;
                ensures result == a || result == b;
                => a < b ? a : b;

            [Total, NoAlloc]
            static verified int Quota(int budget, int request)
                requires budget >= 0 && request >= 0;
                ensures result <= budget && result >= 0;
                => Min(budget, request);
            """, dialect: true, options: s_il);
        Assert.NotEmpty(result.VerifiedImage);
        Assert.All(result.Methods, method =>
        {
            Assert.Equal(64, method.CilSha256!.Length);
            Assert.Contains(method.Obligations, obligation => obligation.Layer == "cil" && obligation.Kind == "ZPH4002");
        });
    }

    [Theory]
    [InlineData("static verified bool Flag(bool x, bool y) => x && !y;")]
    [InlineData("static verified int Less(int x, int y) => x >= y ? x : y;")]
    [InlineData("static verified byte Low(long x) => (byte)(x & 255);")]
    [InlineData("static verified sbyte Signed(byte x) => unchecked((sbyte)x);")]
    [InlineData("static verified int Shift(int x, int y) => x >>> y;")]
    [InlineData("static verified int Scale(short x) => checked(x * 129);")]
    [InlineData("static verified long Widen(uint x, int y) => (long)x + y;")]
    [InlineData("static verified ulong Bits(uint x) => ((ulong)x << 32) | x;")]
    [InlineData("static verified uint Quotient(uint n, uint d) requires d > 0; => n / d;")]
    [InlineData("static verified long Remainder(long n, long d) requires d > 0; => n % d;")]
    [InlineData("static verified int Branch(uint n) => n > 0x80000000u ? 1 : 0;")]
    [InlineData("static verified int Bound(int n) => Math.Clamp(n, 0, 100);")]
    [InlineData("static verified int Map(int n) => n switch { 1 => 31, 2 => 19, 3 => -1, 4 => 5, 5 => 11, _ => 0 };")]
    [InlineData("static verified int Signed(long n) requires n >= -128 && n <= 127; => checked((sbyte)n);")]
    [InlineData("static verified int Select(bool first, byte a, byte b) => first ? a : b;")]
    [InlineData("static verified int Greater(short x, byte y) => x + y;")]
    [InlineData("static verified uint Mean(uint a, uint b) ensures (ulong)result == ((ulong)a + b) / 2; => (uint)(((ulong)a + b) >> 1);")]
    [InlineData("static verified int F(int n) { while (n > 0) { n--; } while (n < 0) { n++; } return n; }")]
    public void AcceptsModeledMethods(string source) => Pass(source, dialect: true, options: s_il);

    [Theory]
    [InlineData("static class Nested { public static verified int Read(int n) => n; }")]
    [InlineData("static verified int F(int n) { while (n > 0) { while (n > 1) n--; n--; } return n; }")]
    public void DoesNotFallBackForUnsupportedBodies(string method)
    {
        VerificationResult result = Check(method, dialect: true, options: s_il);
        Assert.False(result.Success);
        Assert.Empty(result.VerifiedImage);
        Assert.Contains(result.Diagnostics, d => d.Code == "ZPH4001");
    }

    [Fact]
    public void DetectsDifferentImplementationSatisfyingSameWeakContract()
    {
        static ZephyrCompilation Compile(int value) => ZephyrCompilation.Create([
            SourceDocument.Parse("Weak.zcs",
                $"public static class Weak {{ static verified int F() ensures result > 0; => {value}; }}")
        ]);

        ZephyrCompilation source = Compile(1);
        ZephyrCompilation changed = Compile(2);
        using var stream = new MemoryStream();
        Assert.True(changed.Compilation.Emit(stream).Success);
        var verifier = new ZephyrVerifier();
        Assert.True(verifier.Verify(source, s_il).Success);
        Assert.True(verifier.Verify(changed, s_il).Success);
        VerificationResult mismatch = verifier.VerifyImage(source, ImmutableArray.Create(stream.ToArray()));
        Assert.False(mismatch.Success);
        Assert.Empty(mismatch.VerifiedImage);
        Assert.Equal("ZPH4002", Assert.Single(mismatch.Diagnostics).Code);
    }
}
