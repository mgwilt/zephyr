using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class CilGuardTests
{
    private const string Policy = """
        using Zephyr;
        public static partial class Budget
        {
            [CheckedEntryPoint, Total, Pure, NoAlloc]
            private static verified int Charge(int left, int cost)
                requires cost >= 0 && cost <= left;
                ensures result == left - cost;
                => left - cost;
        }
        """;

    private const string Guard = """
        public static int ChargeChecked(int left, int cost)
        {
            if (cost < 0 || left < cost)
                throw new System.ArgumentException("Rejected");
            return Charge(left, cost);
        }
        """;

    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    private static ZephyrCompilation Compile(string source = Policy, OptimizationLevel level = OptimizationLevel.Release) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Policy.zcs", source)],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: level));

    // Compile a substitute public entry point, leaving the entire private
    // implementation and every contract in the original source tree intact.
    private static ImmutableArray<byte> ReplaceGuard(ZephyrCompilation input, string replacement)
    {
        SyntaxTree generated = input.Compilation.SyntaxTrees.Single(tree => tree.FilePath != "Policy.zcs");
        var wrapper = CSharpSyntaxTree.ParseText("public static partial class Budget { " + replacement + " }",
            (CSharpParseOptions)generated.Options);
        using var stream = new MemoryStream();
        var result = input.Compilation.ReplaceSyntaxTree(generated, wrapper).Emit(stream);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return ImmutableArray.Create(stream.ToArray());
    }

    private static VerificationResult Check(string replacement, string source = Policy)
    {
        var input = Compile(source);
        return new ZephyrVerifier().VerifyImage(input, ReplaceGuard(input, replacement));
    }

    [Theory]
    [InlineData("cost < 0 || left < cost", "cost < 0")]
    [InlineData("left < cost", "left <= cost")]
    [InlineData("Charge(left, cost)", "Charge(cost, left)")]
    [InlineData("Charge(left, cost)", "Charge(left, 0)")]
    public void ReportsCounterexampleForWrongDomainOrArguments(string before, string after)
    {
        var result = Check(Guard.Replace(before, after));
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("ZPH4003", diagnostic.Code);
        Assert.Contains("left", diagnostic.Counterexample!.Keys);
        Assert.Contains("cost", diagnostic.Counterexample.Keys);
        Assert.True(result.VerifiedImage.IsEmpty);
    }

    [Fact]
    public void ASearchGuardMustRejectExactlyTheInvalidBatches()
    {
        const string Code = """
            using System;
            using Zephyr;
            public static partial class Budget
            {
                [CheckedEntryPoint, Total, Pure, NoAlloc]
                private static verified int Read(ReadOnlySpan<byte> plan)
                    requires forall(d in plan => d == 1 || d == 2);
                    => plan.Length;
            }
            """;
        const string Wrapper = """
            public static int ReadChecked(System.ReadOnlySpan<byte> plan)
            {
                if (System.MemoryExtensions.ContainsAnyExcept<byte>(plan, 1, 2))
                    throw new System.ArgumentException("Rejected");
                return Read(plan);
            }
            """;
        Assert.True(Check(Wrapper, Code).Success);
        foreach (string change in new[] { "1", "0, 1, 2" })
        {
            var result = Check(Wrapper.Replace("1, 2", change, StringComparison.Ordinal), Code);
            var error = Assert.Single(result.Diagnostics);
            Assert.Equal("ZPH4003", error.Code);
            Assert.Equal(change == "1" ? "2" : "0", error.Counterexample!["plan[0]"]);
            Assert.Empty(result.VerifiedImage);
        }
    }

    [Fact]
    public void RejectsAPrefixGuardForAnExactCommandName()
    {
        const string Code = """
            using System;
            using Zephyr;
            public static partial class Budget
            {
                [CheckedEntryPoint, Total, Pure, NoAlloc]
                private static verified int Read(ReadOnlySpan<byte> name)
                    requires name.SequenceEqual("read"u8);
                    ensures result == 4;
                    => name.Length;
            }
            """;
        const string Wrapper = """
            public static int ReadChecked(System.ReadOnlySpan<byte> name)
            {
                if (!System.MemoryExtensions.SequenceEqual<byte>(name, "read"u8))
                    throw new System.ArgumentException("Rejected");
                return Read(name);
            }
            """;
        Assert.True(Check(Wrapper, Code).Success);
        foreach (string candidate in new[]
        {
            Wrapper.Replace("SequenceEqual", "StartsWith"),
            Wrapper.Replace("\"read\"u8", "\"read\\0\"u8")
        })
        {
            var result = Check(candidate, Code);
            var diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal("ZPH4003", diagnostic.Code);
            Assert.NotNull(diagnostic.Counterexample);
            Assert.Empty(result.VerifiedImage);
        }
    }

    [Fact]
    public void RejectsAChangedTerminatorInTheCompiledWrapper()
    {
        const string Code = """
            using System;
            using Zephyr;
            public static partial class Budget
            {
                [CheckedEntryPoint, Total, Pure, NoAlloc]
                private static verified int First(ReadOnlySpan<byte> data)
                    requires data.Contains((byte)10);
                    ensures result >= 0;
                    => data.IndexOf((byte)10);
            }
            """;
        const string Wrapper = """
            public static int FirstChecked(System.ReadOnlySpan<byte> data)
            {
                if (!System.MemoryExtensions.Contains<byte>(data, 10))
                    throw new System.ArgumentException("Rejected");
                return First(data);
            }
            """;
        Assert.True(Check(Wrapper, Code).Success);
        var result = Check(Wrapper.Replace("data, 10", "data, 13"), Code);
        var failure = Assert.Single(result.Diagnostics);
        Assert.Equal("ZPH4003", failure.Code);
        Assert.NotNull(failure.Counterexample);
        Assert.Empty(result.VerifiedImage);
    }

    [Fact]
    public void GuardCannotCycleEvenForRejectedInputs()
    {
        var result = Check(Guard.Replace("throw new System.ArgumentException(\"Rejected\");", "while (true) { }"));
        Assert.Equal("ZPH4001", Assert.Single(result.Diagnostics).Code);
        Assert.Empty(result.VerifiedImage);
    }

    [Fact]
    public void AcceptsDifferentCodeWithTheSameDomain()
    {
        var result = Check(Guard.Replace("cost < 0 || left < cost", "!(left >= cost && cost >= 0)"));
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void VerifiesBoundaryFromUnrestrictedInputs(OptimizationLevel level)
    {
        const string Source = """
            using System;
            using Zephyr;
            using static Zephyr.Contract;
            public readonly record struct Request(uint Revision, int Cost);
            public static partial class Budget
            {
                public static refinement Valid(Request request) => request.Cost > 0;
                [CheckedEntryPoint]
                private static verified (int Left, bool Ok) Pay(Valid request, (int Left, uint Revision) state)
                    requires state.Left >= request.Cost && state.Revision == request.Revision;
                    => (state.Left - request.Cost, true);

                [CheckedEntryPoint]
                private static verified void Record(exclusive int[] output, ReadOnlySpan<int> input)
                    requires output != null && output.Length > 0;
                    requires !input.IsEmpty && input[0] > 0;
                {
                    output[0] = input[0];
                }

                [CheckedEntryPoint]
                private static verified ReadOnlySpan<int> First(Span<int> input, Span<int> other)
                    requires !input.IsEmpty;
                    requires Disjoint<int>(input, other);
                    borrows input[..1];
                    => input[..1];

                [CheckedEntryPoint]
                private static verified byte Limit() => 4;

                [CheckedEntryPoint]
                private static verified int Limit(int input)
                    requires input >= 0;
                    throws InvalidOperationException when input == 0;
                {
                    if (input == 0) throw new InvalidOperationException();
                    return input;
                }
            }
            """;
        var input = Compile(Source, level);
        var result = new ZephyrVerifier().Verify(input, s_il);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        var guards = result.Methods.Where(m => m.GuardSha256 != null).ToArray();
        Assert.Equal(5, guards.Length);
        foreach (var method in guards)
        {
            Assert.Equal(64, method.GuardSha256!.Length);
            Assert.Contains(method.Obligations, o => o.Layer == "guard" && o.Kind == "ZPH4003");
        }

        Assert.Null(result.Methods.Single(m => m.Method.Contains(".Valid(")).GuardSha256);
        var source = new ZephyrVerifier().Verify(input);
        Assert.True(source.Success, string.Join(Environment.NewLine, source.Diagnostics));
        Assert.All(source.Methods, m => Assert.Null(m.GuardSha256));
    }

    [Theory]
    [InlineData("public", "private")]
    [InlineData("ChargeChecked", "Other")]
    [InlineData("int left, int cost", "int cost, int left")]
    [InlineData("int cost)", "int cost = 0)")]
    [InlineData("System.ArgumentException", "System.InvalidOperationException")]
    [InlineData("Charge(left, cost)", "Charge(left, cost) + 1")]
    [InlineData("Charge(left, cost)", "Charge(Charge(left, cost), cost)")]
    [InlineData("Charge(left, cost)", "left - cost")]
    public void RejectsMissingOrNonForwardingBoundary(string before, string after)
    {
        var diagnostic = Assert.Single(Check(Guard.Replace(before, after)).Diagnostics);
        Assert.Equal("ZPH4003", diagnostic.Code);
    }

    private const string BufferPolicy = """
        using System;
        using Zephyr;
        public static partial class Budget
        {
            [CheckedEntryPoint]
            private static verified void Copy(ReadOnlySpan<int> input, exclusive Span<int> output)
                requires !input.IsEmpty && !output.IsEmpty;
            {
                output[0] = input[0];
            }
        }
        """;

    private const string BufferGuard = """
        public static void CopyChecked(System.ReadOnlySpan<int> input, System.Span<int> output)
        {
            if (input.IsEmpty || output.IsEmpty || !Zephyr.Guard.Disjoint<int>(input, output))
                throw new System.ArgumentException("Rejected");
            Copy(input, output);
        }
        """;

    [Theory]
    [InlineData("!Zephyr.Guard.Disjoint<int>(input, output)", "false")]
    [InlineData("Copy(input, output)", "output[0] = 1; Copy(input, output)")]
    [InlineData("if (input.IsEmpty", "output.Clear(); if (input.IsEmpty")]
    [InlineData("Copy(input, output)", "Copy(input.Slice(1), output)")]
    [InlineData("Copy(input, output)", "Copy(output, output)")]
    public void ChecksAliasingAndPreCallEffects(string before, string after)
    {
        var diagnostic = Assert.Single(Check(BufferGuard.Replace(before, after), BufferPolicy).Diagnostics);
        Assert.Equal("ZPH4003", diagnostic.Code);
    }

    [Fact]
    public void AcceptsReorderedSafeChecks()
    {
        var result = Check(BufferGuard, BufferPolicy);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }

    [Fact]
    public void RejectsDereferenceBeforeNullCheck()
    {
        const string Definition = """
            using Zephyr;
            public static partial class Budget
            {
                [CheckedEntryPoint]
                private static verified int Head(int[] values)
                    requires values != null && values.Length > 0;
                    => values[0];
            }
            """;
        const string Wrapper = """
            public static int HeadChecked(int[] values)
            {
                if (values.Length == 0) throw new System.ArgumentException("Empty");
                return Head(values);
            }
            """;
        var diagnostic = Assert.Single(Check(Wrapper, Definition).Diagnostics);
        Assert.Equal("ZPH2006", diagnostic.Code);
        Assert.Equal("null", diagnostic.Counterexample!["values"]);
    }

    [Fact]
    public void ChangingOnlyTheGuardOrItsMetadataChangesTheIncrementalKey()
    {
        var input = Compile();
        var declarations = new Dictionary<IMethodSymbol, MethodContract>(SymbolEqualityComparer.Default);
        var result = ZephyrVerifier.VerifyCore(input, s_il, [], CancellationToken.None, declarations: declarations);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        string? Key(string guard)
        {
            using var image = new CilImage(ReplaceGuard(input, guard), declarations.Values);
            return image.ProofKey(declarations.Values.Single(), CancellationToken.None);
        }

        string? original = Key(Guard);
        Assert.NotNull(original);
        Assert.NotEqual(original, Key(Guard.Replace("left < cost", "left <= cost")));
        Assert.NotEqual(original, Key(Guard.Replace("Rejected", "Invalid!")));
        Assert.NotEqual(original, Key(Guard.Replace("System.ArgumentException", "System.InvalidOperationException")));
        Assert.Null(Key(""));
    }
}
