using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Zephyr.Analyzers;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class IntegrationWithRoslynTests : VerificationTest
{
    [Fact]
    public void RuntimeReferencesMustHaveManagedMetadata()
    {
        DirectoryInfo runtime = Directory.CreateTempSubdirectory("zephyr-runtime-");
        try
        {
            string managed = Path.Combine(runtime.FullName, "System.Private.CoreLib.dll");
            File.Copy(typeof(object).Assembly.Location, managed);
            File.Copy(typeof(IntegrationWithRoslynTests).Assembly.Location, Path.Combine(runtime.FullName, "Application.dll"));
            File.WriteAllBytes(Path.Combine(runtime.FullName, "System.IO.Compression.Native.dll"), [0x4d, 0x5a]);
            Assert.Equal(managed, Assert.Single(ZephyrCompilation.FrameworkAssemblies(runtime.FullName)));
            Assert.DoesNotContain(ZephyrCompilation.DefaultReferences,
                reference => Path.GetFileName(reference.Display) == "System.IO.Compression.Native.dll");
        }
        finally
        {
            runtime.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("static void F() { Requires(false); }", "ZPH0001")]
    [InlineData("static void F() { DependsOn(true); }", "ZPH0001")]
    [InlineData("[Verified, Total, Pure] static int F(int n) { n++; DependsOn(n); return n; }", "ZPH0003")]
    [InlineData("[Verified] int F() => 0;", "ZPH0002")]
    [InlineData("[Verified] static void F() { int n = 0; Requires(n > 0); }", "ZPH0003")]
    [InlineData("[Verified] static void F(int n) { n++; RequiresRefinement(n, n > 0); }", "ZPH0003")]
    [InlineData("[Verified] static void F(int n) { n++; EnsuresOnThrow<ArgumentException>(n > 0); }", "ZPH0003")]
    [InlineData("[Verified, NoAlloc] static int F() { int[] xs = new int[3]; return xs[0]; }", "ZPH0004")]
    [InlineData("[Verified, NoAlloc] static int F(int[] xs) { int[] ys = [1, ..xs]; return ys.Length; }", "ZPH0004")]
    [InlineData("[Verified, NoAlloc] static int F(int[] xs) { System.Span<int> ys = [1, ..xs]; return ys.Length; }", "ZPH0004")]
    [InlineData("[Verified, NoAlloc] static int F(int[] xs) { System.ReadOnlySpan<int> ys = [..xs]; return ys.Length; }", "ZPH0004")]
    [InlineData("[Verified, NoAlloc] static int F(System.Span<int> xs) => xs.ToArray().Length;", "ZPH0004")]
    [InlineData("[Verified, NoAlloc] static int F(int[] xs) => System.Linq.Enumerable.ToArray(xs).Length;", "ZPH0004")]
    [InlineData("[Verified, NoAlloc] static int F(int[] xs) => xs[1..].Length;", "ZPH0004")]
    [InlineData("[Verified, NoAlloc] static bool F(int[] xs) => xs is [1, .. var rest];", "ZPH0004")]
    [InlineData("[Verified, NoAlloc] static bool F(int[] xs) => xs is [1, .. [2]];", "ZPH0004")]
    [InlineData("[Verified] static void F() { int count = 0; count++; Refine(count, count >= 0); }", "ZPH0006")]
    public async Task ReportsEditorDiagnostic(string method, string code)
    {
        SourceDocument source = SourceDocument.Parse("Editor.cs",
            "using Zephyr; using static Zephyr.Contract; class C { " + method + " }");
        var input = ZephyrCompilation.Create([source]);
        ImmutableArray<Diagnostic> errors = await input.Compilation
            .WithAnalyzers([new ContractAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        Diagnostic match = Assert.Single(errors, error => error.Id == code);
        if (code == "ZPH0004")
        {
            string allocated = match.Location.SourceTree!.GetText().ToString(match.Location.SourceSpan);
            Assert.Contains(allocated, new[] { "new int[3]", "xs[1..]", ".. var rest", ".. [2]", "[1, ..xs]", "[..xs]",
                "xs.ToArray()", "System.Linq.Enumerable.ToArray(xs)" });
        }

        Assert.DoesNotContain(errors, error => error.Id == "AD0001");
    }

    [Fact]
    public async Task SpanCapturesAndArrayDiscardsDoNotTriggerAllocationDiagnostics()
    {
        var input = ZephyrCompilation.Create([SourceDocument.Parse("Patterns.cs", """
            using System;
            using Zephyr;
            class Patterns
            {
                [Verified, NoAlloc]
                static int Cost(int x)
                {
                    ReadOnlySpan<int> weights = [1, 3, 5];
                    Span<int> counters = [x, 0];
                    return counters[0] + weights[1];
                }

                [Verified, NoAlloc]
                static bool Inspect(Span<byte> data, byte[] input) =>
                    input is [1, .. _] && input is [.., 2] && data is [.. var view] && view.Length == input[0];
            }
            """)]);
        Assert.Empty(await input.Compilation.WithAnalyzers([new ContractAnalyzer()]).GetAnalyzerDiagnosticsAsync());
    }

    [Fact]
    public void CheckedEntryPointPreservesArrayNullabilityForCallers()
    {
        const string Code = """
            #nullable enable
            using Zephyr;

            public static partial class Frames
            {
                [CheckedEntryPoint]
                private static verified int Size(byte[]? request, byte[] fallback)
                    requires fallback != null;
                    ensures result >= 0;
                    => request == null ? fallback!.Length : request.Length;

                public static int Probe() => SizeChecked(null, new byte[2]);
            }
            """;
        var input = ZephyrCompilation.Create([SourceDocument.Parse("Frames.zcs", Code)]);
        Assert.DoesNotContain(input.Compilation.GetDiagnostics(), d => d.Severity >= DiagnosticSeverity.Warning);
        var method = Assert.IsAssignableFrom<IMethodSymbol>(Assert.Single(input.Compilation
            .GetTypeByMetadataName("Frames")!.GetMembers("SizeChecked")));
        Assert.Equal(NullableAnnotation.Annotated, method.Parameters[0].NullableAnnotation);
        Assert.Equal(NullableAnnotation.NotAnnotated, method.Parameters[1].NullableAnnotation);
        using var output = new MemoryStream();
        Assert.True(input.Compilation.Emit(output).Success);
        Type type = Assembly.Load(output.ToArray()).GetType("Frames", throwOnError: true)!;
        Assert.Equal(2, type.GetMethod("Probe")!.CreateDelegate<Func<int>>()());
    }

    [Fact]
    public void EmitsGuardedEntryPointAndErasesGhostExpressions()
    {
        const string Code = """
            using Zephyr;

            public static partial class Quotas
            {
                [CheckedEntryPoint]
                private static verified int Spend(int left, int cost)
                    requires cost >= 0;
                    requires cost <= left;
                    ensures result == left - cost;
                    ensures result >= 0;
                    => left - cost;
            }
            """;
        var input = ZephyrCompilation.Create([SourceDocument.Parse("Quota.zcs", Code)]);
        VerificationResult verification = new ZephyrVerifier().Verify(input);
        Assert.True(verification.Success, string.Join("\n", verification.Diagnostics));
        using var output = new MemoryStream();
        Assert.True(input.Compilation.Emit(output).Success);
        Type type = Assembly.Load(output.ToArray()).GetType("Quotas", throwOnError: true)!;
        var spend = type.GetMethod("SpendChecked")!.CreateDelegate<Func<int, int, int>>();
        Assert.Equal(7, spend(10, 3));
        Assert.Throws<ArgumentException>(() => spend(2, 3));
        Assert.Throws<ArgumentException>(() => spend(3, -1));
        byte[] instructions = type.GetMethod("Spend", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetMethodBody()!.GetILAsByteArray()!;
        Assert.Equal(new byte[] { 0x02, 0x03, 0x59, 0x2a }, instructions);
    }

    [Fact]
    public void RejectsUnprotectedEntryPoint() =>
        Fail("ZPH0005", "[CheckedEntryPoint, Verified] public static int F(int x) => x;");

    [Fact]
    public void PreservesColumnsAndOriginalExpressions()
    {
        const string Code = """
            static verified int F(int n)
                ensures result == n;
                => n + 1;
            """;
        VerificationDiagnostic error = Fail("ZPH2001", Code, dialect: true);
        Assert.Equal(7, error.Related!.Line);
        Assert.Equal(13, error.Related.Column);
        Assert.Contains("result == n", error.Message);
        Assert.Equal(8, error.Location.Line);
    }

    [Fact]
    public void DoesNotRewriteEscapedNamesCommentsOrStrings()
    {
        const string Code = """
            static string Label() => "requires result == old(x);";
            // verified static void Unused() requires false; {}
            static verified int Id(int @result) ensures result == @result; => @result;
            """;
        Assert.Single(Pass(Code, dialect: true).Methods);
    }
}
