using System.Linq;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class GhostTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    [InlineData(NativeTarget.MacOSArm64)]
    public void ProofBookkeepingDoesNotChangeTheInstructions(NativeTarget target)
    {
        const string Source = """
            [Total, NoAlloc, Pure]
            static verified int Run(int n)
                requires n >= 0;
                ensures result == 0;
            {
                int remaining = n;
                ghost long used = 0;
                while (remaining > 0)
                {
                    invariant remaining >= 0;
                    invariant remaining <= n;
                    invariant used == (long)n - remaining;
                    decreases remaining;
                    ghost var before = (Remaining: remaining, Used: used);
                    remaining--;
                    ghost used = checked(used + 1);
                    assert used == before.Used + 1 && remaining == before.Remaining - 1;
                }

                assert used == n;
                return remaining;
            }
            """;
        string erased = string.Join("\n", Source.Split('\n').Where(line =>
            !line.Contains("ghost ") && !line.Contains("invariant used") && !line.Contains("assert ")));
        var options = new VerificationOptions { NativeTarget = target };
        var checkedMethod = Pass(Source, dialect: true, options);
        var plain = Pass(erased, dialect: true, options);
        MethodVerification proof = Assert.Single(checkedMethod.Methods);
        MethodVerification original = Assert.Single(plain.Methods);
        Assert.Equal(original.ContractHash, proof.ContractHash);
        Assert.Equal(original.CilSha256, proof.CilSha256);
        Assert.Equal(original.Arm64Sha256, proof.Arm64Sha256);
        Assert.Equal(original.X64Sha256, proof.X64Sha256);
        Assert.True(proof.Obligations.Length > original.Obligations.Length);
        Assert.True(checkedMethod.NativeObject!.Image.SequenceEqual(plain.NativeObject!.Image));
    }

    [Fact]
    public void CSharpOutVariablesHaveTheSameSemantics() =>
        Pass("""
            [Verified, Pure, Total, NoAlloc]
            static long Delta(int value)
            {
                Ghost(Bind(out long recorded, value));
                Ghost(Bind(out recorded, recorded + 1));
                Assert(recorded > value);
                return (long)value + 1;
            }
            """, options: s_il);

    [Fact]
    public void BufferSnapshotsFreezeTheCurrentStoreAndDoNotBlockMoves() =>
        Pass("""
            static verified void Record(Span<byte> data)
                requires data.Length >= 2;
                modifies data[..2];
            {
                data[0] = 9;
                ghost var first = data;
                ghost var alias = first[..1];
                ghost var original = old(data);
                move var owner = data;
                owner[0] = 4;
                owner[1] = 3;
                assert first[0] == 9 && alias[0] == 9;
                assert first[1] == old(data[1]);
                assert original[0] == old(data[0]);
                assert owner[0] == 4;
            }
            """, dialect: true, s_il);

    [Fact]
    public void FailureShowsTheCapturedState()
    {
        VerificationDiagnostic failure = Fail("ZPH2008", """
            static verified void Changed(Span<int> data)
                requires data.Length == 1;
                modifies data;
            {
                data[0] = 1;
                ghost var saved = data;
                ghost var audit = (Count: 1, First: data[0]);
                data[0] = 2;
                assert data[0] == saved[0];
            }
            """, dialect: true);
        Assert.Equal("1", failure.Counterexample!["$ghost.saved[0]"]);
        Assert.Equal("1", failure.Counterexample["$ghost.audit.First"]);
    }

    [Fact]
    public void AllowsTransferredViewsOnlyInsideProofStatements() =>
        Pass("""
            static verified void Change(Span<int> buffer)
                requires buffer.Length == 1;
                modifies buffer;
            {
                move var data = buffer;
                ghost var entry = buffer[0];
                data[0] = 0;
                assert entry == old(buffer[0]);
            }
            """, dialect: true, s_il);

    [Fact]
    public void TracksGhostWritesAcrossEveryEdge()
    {
        Fail("ZPH2009", """
            static verified void F(int n)
            {
                ghost int seen = 0;
                for (int i = 0; i < n; i++)
                {
                    invariant seen == 0;
                    ghost seen = seen + 1;
                    continue;
                }
            }
            """, dialect: true);
        Fail("ZPH2008", """
            static verified int F(int n)
            {
                ghost int seen = 0;
                for (int i = 0; i < n; i++)
                {
                    ghost seen = 1;
                }
                assert seen == 0;
                return n;
            }
            """, dialect: true);
    }

    [Fact]
    public void AggregatesCurrentAndEntryViews() =>
        Pass("""
            static verified void Batch(Span<int> work)
                modifies work;
            {
                ghost var initial = Sum<int>(work);
                work.Clear();
                ghost var updated = work;
                assert Sum<int>(updated) == Sum<int>(work);
                assert initial == Sum<int>(old(work));
            }
            """, true, s_il);

    [Theory]
    [InlineData("static verified void F(int x) { ghost var n = 10 / x; }", "ZPH2004")]
    [InlineData("static verified void F(int x) { ghost int n = checked(x + 1); }", "ZPH2003")]
    [InlineData("static verified void F(Span<int> data) { ghost var n = data[0]; }", "ZPH2005")]
    [InlineData("static verified void F() { Span<int> data = stackalloc int[2]; ghost var copy = data; }", "ZPH2015")]
    [InlineData("static verified void F() { ghost var n = new int[2]; }", "ZPH1002")]
    [InlineData("static verified int F(int x) { ghost var n = x; return n; }", "CS0165")]
    [InlineData("static verified int F(int x) { ghost var n = x; n = 2; return n; }", "ZPH2018")]
    [InlineData("static verified void F(int x) { ghost var n = x; return; n = 0; }", "ZPH2018")]
    [InlineData("static verified void F() { int n = 0; ghost n = 2; }", "ZPH2018")]
    [InlineData("static verified void F() { ghost int n = 0; assert old(n) == n; }", "ZPH2018")]
    [InlineData("static verified void F(Span<int> xs) { ghost var saved = xs; ghost saved = xs; }", "ZPH2018")]
    [InlineData("static verified void F() { Ghost(false); }", "ZPH2018")]
    [InlineData("static verified bool F() => Bind(out var n, 1);", "ZPH2018")]
    [InlineData("static verified void F() { assert Bind(out var n, 2); }", "ZPH2018")]
    [InlineData("static verified void F() { ghost var n = Bind(out var inner, 1); }", "ZPH2018")]
    [InlineData("static verified void F(int x) { ghost var n = x; assert n > 0; }", "ZPH2008")]
    [InlineData("static verified void F() { ghost var n = 0; Requires(n > 0); }", "ZPH1003")]
    [InlineData("static void F() { ghost var n = 1; }", "ZPH1001")]
    public void KeepsProofStateSeparateAndChecksEveryExpression(string program, string code) =>
        Fail(code, program, dialect: true);

    [Fact]
    public void RechecksOnlyTheBodyWhenAProofChanges()
    {
        const string Code = """
            static class Work
            {
                static verified int F(int x) ensures result == x;
                {
                    ghost var saved = x;
                    assert x == saved;
                    return x;
                }
                static verified int Caller(int x) => F(x);
            }
            """;
        var session = new VerificationSession();
        var source = SourceDocument.Parse("work.zcs", Code);
        var input = ZephyrCompilation.Create([source]);
        Assert.True(session.Verify(input).Success);
        var edited = input.Replace(source, SourceDocument.Parse("work.zcs", Code.Replace("x == saved", "saved == x")));
        var result = session.Verify(edited);
        Assert.True(result.Success);
        Assert.False(result.Methods[0].Reused);
        Assert.True(result.Methods[1].Reused);
        var bad = input.Replace(source, SourceDocument.Parse("work.zcs", Code.Replace("x == saved", "x > saved")));
        var rejected = session.Verify(bad);
        Assert.Contains(rejected.Diagnostics, d => d.Code == "ZPH2008");
        Assert.DoesNotContain(rejected.Methods, m => m.Verified);
    }
}
