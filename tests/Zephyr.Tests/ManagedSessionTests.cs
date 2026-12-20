using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class ManagedSessionTests
{
    private const string Code = """
        static class Rules
        {
            static verified int Debit(int x) requires x > 0; ensures result == x - 1; => x - 1;
            static verified int Invoke(int n) requires n > 0; ensures result == n - 1; => Debit(n);
            static verified bool Enabled(bool approved) => approved;
        }
        """;

    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    private static ZephyrCompilation Compile(string text) =>
        ZephyrCompilation.Create([SourceDocument.Parse("policy.zcs", text)]);

    [Fact]
    public void ReemitsTheCurrentAssemblyAndReusesOnlyUnchangedProofs()
    {
        var session = new VerificationSession();
        ZephyrCompilation source = Compile(Code);
        var original = session.Verify(source, s_il);
        Assert.True(original.Success);
        Assert.All(session.Verify(source, s_il).Methods, m => Assert.True(m.Reused));
        ZephyrCompilation patch = source.Replace(source.Sources.Single(),
            SourceDocument.Parse("policy.zcs", Code.Replace("=> x - 1", "=> checked(x - 1)")));
        var edited = session.Verify(patch, s_il);
        Assert.True(edited.Success);
        Assert.False(edited.Methods[0].Reused);
        Assert.True(edited.Methods[1].Reused);
        Assert.True(edited.Methods[2].Reused);
        Assert.NotEqual(original.Methods[0].CilSha256, edited.Methods[0].CilSha256);
        Assert.False(original.VerifiedImage.SequenceEqual(edited.VerifiedImage));
        var fresh = new ZephyrVerifier().Verify(patch, s_il);
        Assert.True(fresh.VerifiedImage.SequenceEqual(edited.VerifiedImage));
        Assert.Equal(fresh.Methods.Select(m => m.CilSha256), edited.Methods.Select(m => m.CilSha256));
        var archive = session.Verify(patch, s_il with { IncludeQueries = true });
        Assert.DoesNotContain(archive.Methods, m => m.Reused);
        Assert.All(archive.Methods.SelectMany(m => m.Obligations), o => Assert.NotNull(o.Query));
    }

    [Fact]
    public void RechecksTheLockEvenForTheSameCompilation()
    {
        var session = new VerificationSession();
        var source = Compile(Code);
        ContractLock original = ContractLock.Create(session.Verify(source, s_il));
        ContractLock changed = ContractLock.Create(new ZephyrVerifier().Verify(Compile(Code.Replace("requires x > 0;", ""))));
        var rejected = session.Verify(source, s_il, changed);
        Assert.Empty(rejected.VerifiedImage);
        Assert.Equal("ZPH3001", Assert.Single(rejected.Diagnostics).Code);
        var accepted = session.Verify(source, s_il, original);
        Assert.True(accepted.Success);
        Assert.All(accepted.Methods, m => Assert.True(m.Reused));
    }

    [Fact]
    public void RechecksContractsAndSuppressesTheBinaryOnDependencyFailure()
    {
        var session = new VerificationSession();
        Assert.True(session.Verify(Compile(Code), s_il).Success);
        var broken = session.Verify(Compile(Code.Replace("=> x - 1", "=> x")), s_il);
        Assert.Empty(broken.VerifiedImage);
        Assert.Contains(broken.Diagnostics, error => error.Code == "ZPH1008");
        Assert.False(broken.Methods[1].Reused);
        Assert.False(broken.Methods[1].Verified);
        var narrower = session.Verify(Compile(Code.Replace("requires x > 0", "requires x > 1")), s_il);
        Assert.Empty(narrower.VerifiedImage);
        Assert.Equal("ZPH2002", Assert.Single(narrower.Diagnostics).Code);
        Assert.True(narrower.Methods[2].Reused);
        Assert.All(session.Verify(Compile(Code), s_il).Methods, m => Assert.True(m.Reused));
    }

    [Theory]
    [InlineData("static verified int F(int x, int y) => Math.Min(x, y);", "Min", "Max")]
    [InlineData("static verified int F(int[] a) requires a != null && a.Length > 0; => a.AsSpan(Index.FromEnd(1)).Length;", "FromEnd", "FromStart")]
    [InlineData("static verified int F(int[] a) requires a != null; => a.AsSpan(Range.StartAt(0)).Length;", "StartAt", "EndAt")]
    [InlineData("static verified int F(ReadOnlySpan<byte> b) requires b.Length >= 4; => System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b);", "BigEndian", "LittleEndian")]
    [InlineData("static verified int F() throws ArgumentException when true; { throw new ArgumentException(\"a\"); }", "\"a\"", "\"b\"")]
    [InlineData("static verified int F() throws ArgumentException when true; { throw new ArgumentException(); }", "ArgumentException", "InvalidOperationException")]
    [InlineData("static verified int F((int X, int Y) pair) => pair.X;", "pair.X", "pair.Y")]
    [InlineData("static verified byte F() { ReadOnlySpan<byte> a = stackalloc byte[] {1,2,3,4,5,6,7,8}; return a[0]; }", "1,2", "9,2")]
    [InlineData("static verified byte F() { byte[] a = [1,2,3,4,5,6,7,8]; return a[0]; }", "1,2", "9,2")]
    [InlineData("static verified byte F() { ReadOnlySpan<byte> a = [1,2,3,4]; return a[0]; }", "1,2", "9,2")]
    [InlineData("static verified int F() { ReadOnlySpan<int> a = [1,2,3,4]; return a[0]; }", "1,2", "9,2")]
    [InlineData("static verified int F(byte x) { Span<byte> a = [x,1]; return a.Length; }", "byte", "sbyte")]
    [InlineData("static verified int F() => Array.Empty<int>().Length;", "<int>", "<byte>")]
    public void SameInstructionsWithDifferentMetadataAreDifferentProofInputs(string method, string find, string replace)
    {
        static (string Hash, string Key) Identity(string text)
        {
            var input = Compile("using System; static class Values { " + text + " }");
            var declarations = new Dictionary<IMethodSymbol, MethodContract>(SymbolEqualityComparer.Default);
            var result = ZephyrVerifier.VerifyCore(input, s_il, [], CancellationToken.None, declarations: declarations);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            using var image = new CilImage(result.VerifiedImage, declarations.Values);
            string? key = image.ProofKey(declarations.Values.Single(), CancellationToken.None);
            Assert.NotNull(key);
            return (result.Methods[0].CilSha256!, key);
        }

        var original = Identity(method);
        var replacement = Identity(method.Replace(find, replace));
        Assert.Equal(original.Hash, replacement.Hash);
        Assert.NotEqual(original.Key, replacement.Key);
    }

    [Fact]
    public void CheckedTupleAndSpanBodiesCanBeReused()
    {
        const string Policies = """
            using System;
            static class Operations
            {
                static verified (byte, byte) Head(ReadOnlySpan<byte> data)
                    requires data.Length >= 2;
                    => (data[0], data[1]);
                static verified bool Same(ReadOnlySpan<byte> data)
                    requires data.Length >= 2;
                    => Head(data) == (0, 0);
            }
            """;
        var session = new VerificationSession();
        var run = session.Verify(Compile(Policies), s_il);
        Assert.True(run.Success, string.Join("\n", run.Diagnostics));
        var next = session.Verify(Compile(Policies), s_il);
        Assert.True(next.Success);
        Assert.All(next.Methods, m => Assert.True(m.Reused));
    }
}
