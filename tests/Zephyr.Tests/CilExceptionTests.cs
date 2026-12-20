using System;
using System.Collections.Immutable;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class CilExceptionTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    private const string Library = """
        using System;
        using Zephyr;
        public static class Runner
        {
            public static verified int Reserve(int count, Span<int> journal)
                requires journal.Length >= 2;
                throws ArgumentOutOfRangeException when count < 0;
                throws InvalidOperationException when count == 0;
                modifies journal;
                ensures result == count;
            {
                journal[0] = count;
                if (count < 0)
                {
                    journal[1] = 17;
                    throw new ArgumentOutOfRangeException(nameof(count), "Negative");
                }
                if (count == 0) throw new InvalidOperationException("Empty");
                return count;
            }
        }
        """;

    private static ZephyrCompilation Compile(string source, OptimizationLevel optimization = OptimizationLevel.Release) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Policy.zcs", source)], options: new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary, optimizationLevel: optimization));

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void ComparesEveryExitAndAllWrites(OptimizationLevel optimization)
    {
        var result = new ZephyrVerifier().Verify(Compile(Library, optimization), s_il);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.NotNull(Assert.Single(result.Methods).CilSha256);
    }

    [Theory]
    [InlineData("Negative", "Different", "ZPH4002")]
    [InlineData("nameof(count)", "\"request\"", "ZPH4002")]
    [InlineData("17;", "18;", "ZPH4002")]
    [InlineData("journal[1] = 17;", "", "ZPH4002")]
    [InlineData("InvalidOperationException(\"Empty\")", "InvalidOperationException()", "ZPH4002")]
    [InlineData("InvalidOperationException(\"Empty\")", "ArgumentException(\"Empty\")", "ZPH2012")]
    [InlineData("if (count < 0)", "if (count <= 0)", "ZPH2012")]
    [InlineData("if (count == 0)", "if (count == 1)", "ZPH2012")]
    [InlineData("if (count == 0) throw new InvalidOperationException(\"Empty\");", "", "ZPH2012")]
    [InlineData("InvalidOperationException(\"Empty\")", "InvalidOperationException(count.ToString())", "ZPH4001")]
    [InlineData("throw new InvalidOperationException(\"Empty\");", "throw null!;", "ZPH4001")]
    public void RejectsChangesToTheImplementation(string original, string updated, string code)
    {
        using var stream = new MemoryStream();
        var emission = Compile(Library.Replace(original, updated)).Compilation.Emit(stream);
        Assert.True(emission.Success, string.Join(Environment.NewLine, emission.Diagnostics));
        var result = new ZephyrVerifier().VerifyImage(Compile(Library), ImmutableArray.Create(stream.ToArray()));
        Assert.False(result.Success);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(code, diagnostic.Code);
        Assert.Empty(result.VerifiedImage);
        if (original.StartsWith("17", StringComparison.Ordinal))
        {
            Assert.Equal("1", diagnostic.Counterexample!["$index"]);
            Assert.Equal("17", diagnostic.Counterexample["$sourceElement"]);
            Assert.Equal("18", diagnostic.Counterexample["$cilElement"]);
        }
    }

    [Fact]
    public void ComparePreservesMessagesAndParameterNamesWithAnUnchangedContract()
    {
        var verifier = new ZephyrVerifier();
        var reference = Compile(Library);
        var equivalent = Compile(Library.Replace("nameof(count), \"Negative\"", "message: \"Negative\", paramName: \"count\""));
        var changed = Compile(Library.Replace("Negative", "Out of range"));
        Assert.True(verifier.Compare(reference, equivalent).Success);
        Assert.Equal("ZPH4002", Assert.Single(verifier.Compare(reference, changed).Diagnostics).Code);
    }

    [Fact]
    public void PropagatesTheRequirementToCallers()
    {
        var result = Pass("""
            static verified int Debit(int count)
                throws ArgumentOutOfRangeException when count < 1;
                ensures result == count - 1;
            {
                if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));
                return checked(count - 1);
            }
            [NoThrow] static verified int Safe(int n)
                ensures result == (n > 0 ? n - 1 : 0);
                => n <= 0 ? 0 : Debit(n);
            """, dialect: true, s_il);
        Assert.Equal(2, result.Methods.Length);
    }

    [Theory]
    [InlineData("throw new ArgumentException();")]
    [InlineData("throw new ArgumentException(\"\");")]
    [InlineData("throw new ArgumentException((string?)null);")]
    [InlineData("throw new ArgumentException(\"Bad\", nameof(n));")]
    [InlineData("throw new ArgumentException(paramName: nameof(n), message: \"Bad\");")]
    [InlineData("throw new ArgumentException(\"工具\\0❄️\");")]
    public void SupportsThrowOnlyMethods(string statement) =>
        Pass("static verified int F(int n) throws ArgumentException when true; { " + statement + " }",
            dialect: true, s_il);

    [Theory]
    [InlineData("=> n < 0 ? throw new ArgumentException(nameof(n)) : n;")]
    [InlineData("=> n switch { < 0 => throw new ArgumentException(), _ => n };")]
    [InlineData("=> n switch { _ when (n < 0 ? throw new ArgumentException() : n > 1) => n, _ => n };")]
    [InlineData("=> (n >= 0 || (n < 0 ? throw new ArgumentException() : false)) ? n : 0;")]
    [InlineData("{ int value = n >= 0 ? n : throw new ArgumentException(); return value; }")]
    [InlineData("{ if (n < 0) throw new ArgumentException(); return n; }")]
    public void SupportsThrowExpressionsOnOnePath(string body) =>
        Pass("static verified int Read(int n) throws ArgumentException when n < 0; ensures result == n; " + body,
            dialect: true, s_il);

    [Fact]
    public void ChecksTheCorrespondingLoopSegment()
    {
        Pass("""
            static verified int Sum(int count)
                requires count >= 0 && count < 8;
                throws ArgumentException when count > 3;
                ensures result == count;
            {
                int i = 0;
                while (i < count)
                {
                    invariant i >= 0 && i <= count && i <= 3;
                    decreases count - i;
                    if (i == 3) throw new ArgumentException("Too many");
                    i++;
                }

                return i;
            }
            """, dialect: true, s_il);
    }

    [Theory]
    [InlineData("throw new ArgumentException(n.ToString());")]
    [InlineData("throw new ArgumentException(\"invalid\", new Exception());")]
    [InlineData("throw new ArgumentException { Source = \"other\" };")]
    [InlineData("throw null!;")]
    public void DeclinesUnmodeledConstruction(string statement) =>
        Fail("ZPH1002", "static verified void F(int n) throws ArgumentException when true; { " + statement + " }",
            dialect: true);

    [Fact]
    public void DoesNotExportThrowingKernelsAsNativeFunctions()
    {
        var result = new ZephyrVerifier().Verify(Compile(Library), new() { NativeTarget = NativeTarget.LinuxX64 });
        Assert.False(result.Success);
        Assert.Equal("ZPH5001", Assert.Single(result.Diagnostics).Code);
        Assert.Null(result.NativeObject);
    }
}
