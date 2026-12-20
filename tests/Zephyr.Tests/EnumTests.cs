using System;
using System.Collections.Immutable;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class EnumTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    [Theory]
    [InlineData("sbyte", "int8_t", "sbyte.MinValue")]
    [InlineData("byte", "uint8_t", "byte.MaxValue")]
    [InlineData("short", "int16_t", "short.MinValue")]
    [InlineData("ushort", "uint16_t", "ushort.MaxValue")]
    [InlineData("int", "int32_t", "int.MinValue")]
    [InlineData("uint", "uint32_t", "uint.MaxValue")]
    [InlineData("long", "int64_t", "long.MinValue")]
    [InlineData("ulong", "uint64_t", "ulong.MaxValue")]
    public void ExactWidthsSurviveArraySpanTupleAndScalarCalls(string storage, string abi, string value)
    {
        string type = $$"""
            [Flags] public enum Mode : {{storage}} { None, Top = {{value}}, @class = Top }
            """;
        Pass(type + """
            static verified Mode Copy(Mode[] source, Mode[] destination)
                requires source != null && destination != null;
                requires source.Length > 0 && destination.Length > 0;
                modifies destination.AsSpan(0, 1);
                ensures result == old(source[0]) && destination[0] == result;
            {
                destination[0] = source[0];
                return destination[0];
            }
            """, dialect: true, s_il);
        string methods = type + $$"""
            static verified Mode Choose(Mode mode)
                ensures result == (mode == Mode.Top ? Mode.@class : Mode.None);
                => mode == Mode.Top ? mode : Mode.None;

            static verified (Mode First, bool Known) Inspect((Mode State, bool Flag) token)
                ensures result == (token.State, token.Flag && token.State == Mode.Top);
            {
                var (state, enabled) = token;
                return (state, enabled && state == Mode.Top);
            }

            static verified Mode RoundTrip({{storage}} bits)
                ensures ({{storage}})result == bits;
                => (Mode)bits;

            static verified Mode Transfer(ReadOnlySpan<Mode> input, Span<Mode> output)
                requires input.Length > 0 && output.Length > 1;
                modifies output[1..2];
                ensures output[1] == old(input[0]) && result == output[1];
            {
                var slice = output[1..];
                slice[0] = input[0];
                return slice[0];
            }
            """;
        foreach (NativeTarget target in new[] { NativeTarget.LinuxArm64, NativeTarget.LinuxX64 })
        {
            var result = Pass(methods, dialect: true, new() { NativeTarget = target, NativeLibraryName = "tests" });
            Assert.Contains(abi + " zephyr_Subject_Choose(" + abi, result.NativeObject!.Header);
            string bindings = Assert.IsType<string>(result.NativeObject.ManagedBindings);
            Assert.Contains("[global::System.FlagsAttribute]", bindings);
            Assert.Contains($"public enum @Subject_Mode : {storage}", bindings);
            Assert.Contains("@class = unchecked((", bindings);
            Assert.Contains("global::System.ReadOnlySpan<global::Zephyr.Generated.NativeEnums.@Subject_Mode>", bindings);
            Assert.DoesNotContain(CSharpSyntaxTree.ParseText(bindings).GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        }
    }

    [Fact]
    public void EnumDomainIncludesUnnamedValuesAndZero()
    {
        const string Definition = """
            enum Verdict : sbyte { Denied = -1, Allowed = 1 }
            static verified bool Run(Verdict status)
                ensures result == (status == Verdict.Allowed);
            """;
        var bad = Fail("ZPH2001", Definition + " => status != Verdict.Denied;", dialect: true);
        Assert.DoesNotContain(bad.Counterexample!["status"], new[] { "-1", "1" });
        Pass(Definition + " => status switch { Verdict.Allowed => true, _ => false };", dialect: true, s_il);
        Pass(Definition + " => status == Verdict.Allowed;" + """
            static verified bool Empty() ensures !result; => Run(default);
            """, dialect: true, s_il);
    }

    [Fact]
    public void SignedFlagsRetainWidthAndForeachRetainsElementType()
    {
        const string Methods = """
            [Flags] enum Grant : sbyte { Read = 1, Write = 2, Reserved = -128 }
            static verified Grant Mask(Grant grants)
                ensures result == (grants & (Grant.Read | Grant.Write));
                => grants & (Grant)3;

            [Total, Pure, NoAlloc]
            static verified bool Safe(ReadOnlySpan<Grant> batch)
                ensures result == ForAll(batch, value => (value & Grant.Reserved) == 0);
            {
                foreach (Grant value in batch)
                {
                    if ((sbyte)value < 0) return false;
                }
                return true;
            }
            """;
        Pass(Methods, dialect: true, new() { NativeTarget = NativeTarget.MacOSArm64 });
        Pass(Methods, dialect: true, new() { NativeTarget = NativeTarget.LinuxX64 });
    }

    [Fact]
    public void CheckedConversionTestsRepresentabilityRatherThanDeclaredNames()
    {
        const string Signature = "enum Count : byte { One = 1 } static verified Count ToCount(int n) ";
        const string Body = " ensures (byte)result == n; => checked((Count)n);";
        Pass(Signature + "requires n >= 0 && n <= byte.MaxValue;" + Body, dialect: true, s_il);
        Fail("ZPH2003", Signature + Body, dialect: true);
    }

    [Fact]
    public void OverloadsKeepTheEnumIdentityAtEachCall()
    {
        Pass("""
            enum Tool : uint { Inspect = 0 }
            enum Access : uint { Read = 0 }
            static verified int Id(Tool x) ensures result == 1; => 1;
            static verified int Id(Access x) ensures result == 2; => 2;
            static verified int Id(uint x) ensures result == 3; => 3;
            static verified int All(uint n)
                ensures result == 123;
                => 100 * Id((Tool)n) + 10 * Id((Access)n) + Id(n);
            """, dialect: true, s_il);
    }

    [Theory]
    [InlineData("static verified Access Cast(int n) => (Access)n;", true, false)]
    [InlineData("static verified Access Cast(int n) => (Access)n;", false, true)]
    [InlineData("static verified Access Cast(int n) => unchecked((Access)n);", true, true)]
    [InlineData("static verified Access Cast(int n) { checked { return (Access)n; } }", false, false)]
    [InlineData("static verified Access Cast(Item n) => checked((Access)n);", false, false)]
    [InlineData("static verified Item Cast(Access n) => checked((Item)n);", false, true)]
    [InlineData("static verified sbyte Cast(Access n) => checked((sbyte)n);", false, false)]
    [InlineData("static verified Access Next(Access n) => checked(n + 1);", false, false)]
    [InlineData("static verified byte Distance(Access a, Access b) => checked(a - b);", false, false)]
    [InlineData("static verified Access Next(Access n) { checked { n++; } return n; }", false, false)]
    [InlineData("static verified Access Next(Access n) { checked { n += 1; } return n; }", false, false)]
    [InlineData("static verified (Access, int) Pair(int n) => checked(((Access, int))(n, n));", false, false)]
    [InlineData("static verified (Access, int) Pair((int, int) p) => checked(((Access, int))p);", false, false)]
    public void CheckedContextFollowsTheDefiningMethod(string method, bool checkOverflow, bool valid)
    {
        var document = SourceDocument.Parse("Access.zcs",
            "enum Access : byte { Read = 1 } enum Item : int { None } static class Rules { " + method + " }");
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, checkOverflow: checkOverflow,
            optimizationLevel: OptimizationLevel.Release);
        var input = ZephyrCompilation.Create([document], options: options);
        foreach (var check in new[] { new VerificationOptions(), s_il })
        {
            var result = new ZephyrVerifier().Verify(input, check);
            Assert.True(valid == result.Success, string.Join(Environment.NewLine, result.Diagnostics));
            if (!valid)
            {
                Assert.Equal("ZPH2003", Assert.Single(result.Diagnostics).Code);
            }
        }
    }

    [Theory]
    [InlineData("One = 1", "One = 2")]
    [InlineData("One = 1", "One = 1, Other = 1")]
    [InlineData("One = 1", "Two = 1")]
    [InlineData(": byte", ": sbyte")]
    [InlineData("First F(First x)", "Second F(Second x)")]
    [InlineData("First F(First x)", "byte F(byte x)")]
    [InlineData("ReadOnlySpan<First>", "ReadOnlySpan<Second>")]
    [InlineData("(First, Second)", "(Second, First)")]
    public void RejectsDifferentMetadataEvenForIdenticalBits(string before, string after)
    {
        const string Library = """
            using System;
            namespace Rules;
            public enum First : byte { One = 1 }
            public enum Second : byte { One = 1 }
            public static class Policy
            {
                public static verified First F(First x) => x;
                public static verified int Count(ReadOnlySpan<First> items) => items.Length;
                public static verified (First, Second) Pair((First, Second) p) => p;
            }
            """;
        var verifier = new ZephyrVerifier();
        var baseline = Compile(Library);
        Assert.True(verifier.Verify(baseline, s_il).Success);
        var edited = Compile(Library.Replace(before, after, StringComparison.Ordinal));
        using var stream = new MemoryStream();
        var emitted = edited.Compilation.Emit(stream);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));
        var mismatch = verifier.VerifyImage(baseline, ImmutableArray.Create(stream.ToArray()));
        Assert.False(mismatch.Success);
        Assert.All(mismatch.Diagnostics, issue => Assert.Equal("ZPH4001", issue.Code));
        Assert.Empty(mismatch.VerifiedImage);
    }

    [Fact]
    public void ComparesEnumResultsBeyondThePostcondition()
    {
        const string Original = """
            public enum Decision : sbyte { Deny = -1, Allow = 1 }
            static class Policy { static verified Decision Route(Decision d) => d; }
            """;
        var result = new ZephyrVerifier().Compare(Compile(Original), Compile(Original.Replace("=> d;", "=> Decision.Allow;")));
        var error = Assert.Single(result.Diagnostics);
        Assert.Equal("ZPH4002", error.Code);
        Assert.NotEqual("1", error.Counterexample!["$source"]);
        Assert.Equal("1", error.Counterexample!["$cil"]);
    }

    [Fact]
    public void ChecksAnEnumUsedOnlyByTheErasedContract()
    {
        const string Original = """
            enum Access : byte { Read = 1 }
            static class Rules
            {
                static verified int Echo(int n)
                    requires n == (int)Access.Read;
                    ensures result == n;
                    => n;
            }
            """;
        var verifier = new ZephyrVerifier();
        var baseline = Compile(Original);
        var changed = verifier.Verify(Compile(Original.Replace("Read = 1", "Read = 2")), s_il);
        Assert.True(changed.Success);
        var result = verifier.VerifyImage(baseline, changed.VerifiedImage);
        Assert.Equal("ZPH4001", Assert.Single(result.Diagnostics).Code);
        Assert.Empty(result.VerifiedImage);
    }

    [Fact]
    public void RejectsNameCollisionsOnlyWhenGeneratingManagedBindings()
    {
        const string Source = """
            namespace A { public enum B { Zero } }
            public enum A_B { Zero }
            static class Policy { static verified A.B F(A.B x, A_B y) => x; }
            """;
        var options = new VerificationOptions { NativeTarget = NativeTarget.LinuxX64 };
        var verifier = new ZephyrVerifier();
        var compilation = Compile(Source);
        Assert.True(verifier.Verify(compilation, options).Success);
        var result = verifier.Verify(compilation, options with { NativeLibraryName = "tests" });
        Assert.Equal("ZPH5004", Assert.Single(result.Diagnostics).Code);
        Assert.Null(result.NativeObject);
    }

    private static ZephyrCompilation Compile(string source) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Policy.zcs", source)]);
}
