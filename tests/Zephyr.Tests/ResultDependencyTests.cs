using System;
using System.Collections.Immutable;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class ResultDependencyTests : VerificationTest
{
    private const string Policy = """
        [Total, NoAlloc, Pure]
        public static verified int PublicCode(int kind, int privateId)
            depends on kind;
            ensures result == 0 || result == 1;
            => kind == 7 ? 1 : 0;
        """;

    private const string Composition = """

        [Total, NoAlloc, Pure]
        public static verified (int Code, bool Ok) Audit(int kind, int privateId, bool allowed)
            depends on (kind, allowed);
            ensures result.Code == 0 || result.Code == 1;
        {
            if (!allowed) return (0, false);
            return (PublicCode(kind, privateId), true);
        }
        """;

    private static ZephyrCompilation Compile(string methods, OptimizationLevel level = OptimizationLevel.Release) =>
        ZephyrCompilation.Create([SourceDocument.Parse("audit.zcs",
            "using System; using Zephyr; public static partial class C {\n" + methods + "\n}")],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: level));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DistinctOutcomesRequireDistinctObservations(bool il)
    {
        var options = new VerificationOptions { CheckIntermediateLanguage = il, IncludeQueries = true };
        var result = Pass(Policy + Composition, dialect: true, options);
        Assert.All(result.Methods, method =>
        {
            ProofObligation proof = Assert.Single(method.Obligations, o => o.Kind == "ZPH2021");
            Assert.Equal("source", proof.Layer);
            Assert.Contains("other.", proof.Query);
            Assert.Contains("program.", proof.Query);
        });

        // This body still satisfies its ordinary result range.
        var leak = Check(Policy.Replace("kind == 7", "privateId == 7"), dialect: true, options);
        var error = Assert.Single(leak.Diagnostics);
        Assert.Equal("ZPH2021", error.Code);
        Assert.Equal(8, error.Location.Line);
        Assert.Equal(16, error.Location.Column);
        var inputs = error.Counterexample!;
        Assert.Equal(inputs["kind"], inputs["$other.kind"]);
        Assert.Equal(inputs["$observation"], inputs["$otherObservation"]);
        Assert.NotEqual(inputs["$result"], inputs["$otherResult"]);
        Assert.Equal(inputs["privateId"] == "7" ? "1" : "0", inputs["$result"]);
        Assert.Equal(inputs["$other.privateId"] == "7" ? "1" : "0", inputs["$otherResult"]);
        Assert.Empty(leak.VerifiedImage);
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void InputGuardAndContractErasureSurviveEitherBuild(OptimizationLevel level)
    {
        string method = Policy.Replace("public static", "private static")
            .Replace("Pure]", "Pure, CheckedEntryPoint]").Replace("depends on kind;", """
                depends /* observation */ on kind;
                requires privateId >= 0;
                """);
        var options = new VerificationOptions { CheckIntermediateLanguage = true };
        var verifier = new ZephyrVerifier();
        var result = verifier.Verify(Compile(method, level), options);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.Contains(result.Methods[0].Obligations, o => o.Kind == "ZPH4003");
        var plain = verifier.Verify(Compile(method.Replace("depends /* observation */ on kind;", ""), level), options);
        Assert.True(plain.Success);
        Assert.Equal(result.Methods[0].CilSha256, plain.Methods[0].CilSha256);
        Assert.NotEqual(result.Methods[0].ContractHash, plain.Methods[0].ContractHash);
    }

    [Fact]
    public void TwoRunsCanTakeOppositeBranchesAndReturnDifferentRecordFields()
    {
        const string Code = """
            public readonly record struct Entry(byte Kind, bool Ok);
            [Total, Pure]
            public static verified Entry Report(byte kind, int privateId)
                depends on kind;
            {
                if (privateId == 42) return new Entry(kind, false);
                return new Entry(kind, true);
            }
            """;
        var failure = Fail("ZPH2021", Code, dialect: true);
        var inputs = failure.Counterexample!;
        Assert.Equal(inputs["$result.Kind"], inputs["$otherResult.Kind"]);
        Assert.NotEqual(inputs["$result.Ok"], inputs["$otherResult.Ok"]);
        Assert.Contains("42", new[] { inputs["privateId"], inputs["$other.privateId"] });
        Pass(Code.Replace("kind, false", "kind, true"), true, new() { CheckIntermediateLanguage = true });
    }

    [Fact]
    public void AHelperCanKeepItsExactChoicePrivate()
    {
        // The range alone cannot constrain two independent invocations to
        // agree. The dependency is the only available reason they must.
        Pass(Policy + Composition, true);
        Fail("ZPH2021", Policy.Replace("depends on kind;", "") + Composition, true);
        Fail("ZPH2021", Policy + Composition.Replace("PublicCode(kind, privateId)", "PublicCode(privateId, kind)"), true);
        var result = Check(Policy.Replace("kind == 7", "privateId == 7") + Composition, true);
        Assert.Contains(result.Diagnostics, d => d.Code == "ZPH1008");
        Assert.All(result.Methods, m => Assert.False(m.Verified));
    }

    [Fact]
    public void ADependencyAlsoRelatesCallsWithinOneExecution()
    {
        Pass(Policy + """
            static verified int Compare(int kind, int left, int right)
                ensures result == 0;
                => PublicCode(kind, left) - PublicCode(kind, right);
            """, true, new() { CheckIntermediateLanguage = true });
    }

    [Fact]
    public void OrdinaryCSharpAndContextualNamesAreSupported()
    {
        Pass("""
            [Verified, Total, Pure]
            static int Public(int depends, int on)
            {
                DependsOn(depends & 7);
                return depends & 3;
            }
            """, options: new() { CheckIntermediateLanguage = true });
        Pass("""
            [Total, Pure]
            static verified int Public(int depends, int on)
                depends on depends;
            {
                int value = depends;
                on += 1;
                return value;
            }
            """, true);
    }

    [Theory]
    [InlineData("requires id >= 1;")]
    [InlineData("requires id < 0 || id == 0;")]
    public void RestrictsBothExecutionsToTheValidDomain(string condition)
    {
        string method = "[Total, Pure] static verified bool Flag(int id) depends on 0; " + condition + " => id > 0;";
        Pass(method, true);
        Fail("ZPH2021", method.Replace(condition, ""), true);
    }

    [Fact]
    public void EachHeapHasIndependentContentsLengthsAliasingAndOrigins()
    {
        const string Code = """
            [Total, Pure]
            static verified byte Event(ReadOnlySpan<byte> input)
                requires input.Length == 2;
                depends on (First: input[0], input.Length);
                => input[1];
            """;
        var inputs = Fail("ZPH2021", Code, true).Counterexample!;
        Assert.Equal("0", inputs["input.Start"]);
        Assert.Equal("0", inputs["$other.input.Start"]);
        Assert.Equal(inputs["input[0]"], inputs["$other.input[0]"]);
        Assert.Equal(inputs["input[0]"], inputs["$observation.First"]);
        Assert.NotEqual(inputs["input[1]"], inputs["$other.input[1]"]);
        Pass(Code.Replace("=> input[1]", "=> input[0]"), true, new() { CheckIntermediateLanguage = true });
        Fail("ZPH2021", """
            [Total, Pure]
            static verified bool Alias(int[] a, int[] b)
                requires a != null && b != null;
                depends on (a.Length, b.Length);
                => a == b;
            """, true);
        Fail("ZPH2021", """
            [Total, Pure]
            static verified bool Empty(ReadOnlySpan<byte> input) depends on 0; => input.IsEmpty;
            """, true);
    }

    [Fact]
    public void LoopHeadsCanDifferEvenWhenTheReturnCannot()
    {
        const string method = """
            [Total, Pure, NoAlloc]
            static verified int Project(int kind, int steps)
                requires steps >= 0;
                depends on kind;
            {
                int i = 0;
                while (i < steps)
                {
                    invariant i >= 0 && i <= steps;
                    decreases steps - i;
                    i++;
                }
                return kind;
            }
            """;
        Pass(method, true, new() { CheckIntermediateLanguage = true });
        var failure = Fail("ZPH2021", method.Replace("return kind;", "return i;"), true);
        var pair = failure.Counterexample!;
        Assert.Equal(pair["steps"], pair["$result"]);
        Assert.Equal(pair["$other.steps"], pair["$otherResult"]);
        Assert.NotEqual(pair["steps"], pair["$other.steps"]);
    }

    [Fact]
    public void AChangingParameterDoesNotChangeTheObservation()
    {
        const string method = """
            [Total, Pure]
            static verified int Emit(int visible, int id)
                depends on visible;
            {
                visible = id;
                return visible;
            }
            """;
        var pair = Fail("ZPH2021", method, true).Counterexample!;
        Assert.Equal(pair["visible"], pair["$other.visible"]);
        Assert.Equal(pair["id"], pair["$result"]);
        Assert.NotEqual(pair["id"], pair["$other.id"]);
    }

    [Fact]
    public void ChangingAModelUsedOnlyByTheObservationChangesTheLock()
    {
        const string method = """
            static model bool Group(int id) => id == 0;
            [Total, Pure] static verified int Emit(int id) depends on Group(id); => 1;
            """;
        ContractLock original = ContractLock.Create(Pass(method, true));
        var changed = original.Enforce(Pass(method.Replace("id == 0", "id < 10"), true));
        Assert.Contains(changed.Diagnostics, issue => issue.ContractChange?.Kind == "binding" &&
            issue.Method!.Contains(".Emit(", StringComparison.Ordinal));
    }

    [Fact]
    public void AProjectionCanUseAPredicateOrSearchWithoutRevealingThePosition()
    {
        const string Search = """
            [Total, Pure]
            static verified bool HasSeparator(ReadOnlySpan<byte> input)
                depends on input.Contains((byte)9);
                => input.IndexOf((byte)9) >= 0;
            """;
        Pass(Search, true, new() { CheckIntermediateLanguage = true });
        Pass(Search.Replace("input.Contains((byte)9)", "exists(b in input => b == 9)"), true);
        Fail("ZPH2021", Search.Replace(">= 0", "== 0").Replace("depends on", "requires input.Length == 2; depends on"), true);
    }

    [Fact]
    public void ChecksTheEntryObservationEvenIfTheBodyNeverReadsIt()
    {
        Fail("ZPH2005", """
            [Total, Pure] static verified int Code(ReadOnlySpan<int> input) depends on input[0]; => 1;
            """, true);
        Fail("ZPH2004", "[Total, Pure] static verified int F(int x) depends on 1 / x; => 1;", true);
        Fail("ZPH1004", "[Total, Pure] static verified int F(int x) requires false; depends on x; => x;", true);
        Fail("ZPH1003", "[Total, Pure] static verified int F(int x) depends on result; => x;", true);
        Fail("ZPH1003", "[Verified, Total, Pure] static int F(int x) { x++; DependsOn(x); return x; }");
        Fail("ZPH1003", "[Total, Pure] static verified int F(int x) depends on old(x); => x;", true);
    }

    [Theory]
    [InlineData("[Pure] static verified int F(int x) depends on x; => x;")]
    [InlineData("[Total] static verified int F(int x) depends on x; => x;")]
    [InlineData("[Pure, Total] static verified void F(int x) depends on x; { }")]
    [InlineData("[Pure, Total] static verified int F(int x) depends on x; depends on x; => x;")]
    [InlineData("[Pure, Total] static verified int F(int[] x) depends on x; => 0;")]
    public void RejectsInvalidShapes(string method) => Fail("ZPH1017", method, true);

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.MacOSArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void ErasesTheClauseAndChecksTheExecutableCode(NativeTarget target)
    {
        var options = new VerificationOptions { NativeTarget = target, NativeLibraryName = "policy" };
        var with = Pass(Policy + Composition, true, options);
        var without = Pass(Policy.Replace("depends on kind;", "") +
            Composition.Replace("depends on (kind, allowed);", ""), true, options);
        Assert.Equal(with.NativeObject!.Sha256, without.NativeObject!.Sha256);
        Assert.Equal(with.NativeObject.ManagedBindings, without.NativeObject.ManagedBindings);
        var rejected = Check(Policy.Replace("kind == 7", "privateId == 7") + Composition, true, options);
        Assert.False(rejected.Success);
        Assert.Null(rejected.NativeObject);
        Assert.Contains(rejected.Diagnostics, d => d.Code == "ZPH2021");
    }

    [Fact]
    public void AStaleImplementationCannotReturnPrivateData()
    {
        var current = Compile(Policy);
        var edited = Compile(Policy.Replace("kind == 7", "privateId == 7"));
        using var stream = new MemoryStream();
        Assert.True(edited.Compilation.Emit(stream).Success);
        var result = new ZephyrVerifier().VerifyImage(current, ImmutableArray.Create(stream.ToArray()));
        Assert.Empty(result.VerifiedImage);
        Assert.Contains(result.Diagnostics, issue => issue.Code == "ZPH4002");
    }

    [Fact]
    public void ChangingAProjectionInvalidatesCallersAndTheLock()
    {
        var session = new VerificationSession();
        var options = new VerificationOptions { CheckIntermediateLanguage = true };
        var baseline = Compile(Policy + Composition);
        var before = session.Verify(baseline, options);
        Assert.True(before.Success);
        Assert.All(session.Verify(baseline, options).Methods, method => Assert.True(method.Reused));
        var replacement = Compile(Policy.Replace("depends on kind;", "depends on (kind, privateId);") + Composition);
        var result = session.Verify(replacement, options);
        Assert.False(result.Success);
        Assert.All(result.Methods, method => Assert.False(method.Reused));
        Assert.Contains(result.Diagnostics, error => error.Code == "ZPH2021");
        Assert.All(session.Verify(baseline, options).Methods, method => Assert.True(method.Reused));
        var removed = Compile(Policy + Composition.Replace("depends on (kind, allowed);", ""));
        var locked = session.Verify(removed, options, ContractLock.Create(before));
        Assert.Equal("ZPH3001", Assert.Single(locked.Diagnostics).Code);
    }
}
