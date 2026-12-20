using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class BindingValidationTests
{
    private const string Source = """
        using System;
        using Zephyr;

        public enum State : byte { Ready = 1, Done = 2 }
        public readonly record struct Credit(int Limit, int Used, State Step, bool Allowed);

        public static class Gate
        {
            public static model bool Ready(Credit item) => item.Step == State.Ready && item.Allowed;
            public static verified Credit Update(Credit item, int amount)
                requires Ready(item);
                requires amount >= 0 && amount <= item.Limit;
                => item with { Used = amount, Step = State.Done };
            public static verified uint Choose(uint first, uint second)
                requires first < second;
                => first;
            public static verified int Read(ReadOnlySpan<byte> message)
                requires message.SequenceEqual("re\"ad\r\n\0"u8);
                => message.Length;
            public static verified int Split(ReadOnlySpan<byte> message)
                requires message.IndexOf((byte)10) == 0;
                => message[0];
            public static verified int Count(ReadOnlySpan<byte> approvals)
                requires forall(x in approvals => x == 1 || x == 2);
                => approvals.Length;
            public static verified int Label(ReadOnlySpan<long> scores, long low, long high)
                requires exists(x in scores => low <= x && x <= high);
                => scores.Length;
            public static verified void Copy(Span<int> source, exclusive Span<int> output)
                requires source.Length > 0 && output.Length > 0;
                requires source[0] >= 1;
            {
                output[0] = source[0];
            }
        }
        """;

    private static readonly VerificationOptions s_options = new()
    {
        NativeTarget = NativeTarget.LinuxX64,
        NativeLibraryName = "gate",
        IncludeQueries = true
    };

    private static readonly Lazy<Fixture> s_data = new(() => new Fixture());

    private sealed class Fixture
    {
        public ZephyrCompilation Input { get; } = ZephyrCompilation.Create([SourceDocument.Parse("Gate.zcs", Source)]);
        public MethodContract[] Methods { get; }
        public VerificationResult Result { get; }
        public string Text => Result.NativeObject!.ManagedBindings!;

        public Fixture()
        {
            var contracts = new Dictionary<IMethodSymbol, MethodContract>(SymbolEqualityComparer.Default);
            Result = ZephyrVerifier.VerifyCore(Input, s_options, [], CancellationToken.None, declarations: contracts);
            Assert.True(Result.Success, string.Join(Environment.NewLine, Result.Diagnostics));
            Methods = [.. contracts.Values];
        }
    }

    private static VerificationDiagnostic? Change(string before, string after)
    {
        var data = s_data.Value;
        Assert.Contains(before, data.Text);
        var reports = data.Result.Methods.ToBuilder();
        return BindingValidator.Validate(data.Text.Replace(before, after), data.Input,
            s_options, data.Methods, reports, CancellationToken.None);
    }

    [Fact]
    public void IncludesObligationsForExactlyTheEmittedEntryPoints()
    {
        foreach (var method in s_data.Value.Result.Methods)
        {
            var checks = method.Obligations.Where(o => o.Layer == "binding").ToArray();
            Assert.Contains(checks, o => o.Kind == "ZPH5008");
            Assert.All(checks, o =>
            {
                Assert.NotEmpty(o.Query!);
                Assert.Equal("unsat", o.Outcome);
                Assert.Equal("Gate.zcs", o.Location.Path);
            });
        }
    }

    [Theory]
    [InlineData("arg0 < arg1", "arg1 > arg0")]
    [InlineData("arg0 < arg1", "arg0 <= arg1 && arg0 != arg1")]
    [InlineData("Overlaps<int>(arg1, arg0)", "Overlaps<int>(arg0, arg1)")]
    public void EquivalentPredicateIsAccepted(string before, string after) => Assert.Null(Change(before, after));

    [Theory]
    [InlineData("arg0 < arg1", "arg0 <= arg1")]
    [InlineData("arg0 < arg1", "arg0 < arg1 && arg0 > 0")]
    [InlineData("@Gate_Ready(arg0)", "arg0.Allowed")]
    [InlineData("(arg0)[0] >= 1", "(arg0)[0] >= 2")]
    [InlineData("!global::System.MemoryExtensions.Overlaps<int>(arg1, arg0)", "true")]
    [InlineData("arg1 <= (arg0).@Limit", "arg1 <= (arg0).@Used")]
    [InlineData("SequenceEqual<byte>(", "StartsWith<byte>(")]
    [InlineData("IndexOf<byte>(", "LastIndexOf<byte>(")]
    [InlineData("ContainsAnyExcept<byte>(", "ContainsAny<byte>(")]
    [InlineData("ContainsAnyInRange<long>(", "ContainsAnyExceptInRange<long>(")]
    [InlineData("arg1 <= arg2 ?", "arg1 < arg2 ?")]
    [InlineData("\"re\\\"ad\\r\\n\\0\"u8", "\"re\\\"ad\\r\\n\"u8")]
    public void ChangedDomainProducesAConcreteWitness(string before, string after)
    {
        var error = Change(before, after);
        Assert.NotNull(error);
        Assert.Equal("ZPH5008", error.Code);
        Assert.NotEmpty(error.Counterexample!);
        Assert.Equal("Gate.zcs", error.Location.Path);
    }

    [Theory]
    [InlineData("Architecture.X64", "Architecture.Arm64")]
    [InlineData("IsLinux()", "IsMacOS()")]
    [InlineData("LibraryImport(\"gate\"", "LibraryImport(\"other\"")]
    [InlineData("EntryPoint = \"zephyr_Gate_Choose\"", "EntryPoint = \"other\"")]
    [InlineData("DllImportSearchPath.AssemblyDirectory", "DllImportSearchPath.System32")]
    [InlineData("LayoutKind.Sequential", "LayoutKind.Auto")]
    [InlineData("LayoutKind.Sequential", "LayoutKind.Sequential, Pack = 1")]
    [InlineData("public int Item1;\n        public int Item2;", "public int Item2;\n        public int Item1;")]
    [InlineData("int @Limit, int @Used", "int @Used, int @Limit")]
    [InlineData("@Done = unchecked((byte)0x2UL)", "@Done = unchecked((byte)0x3UL)")]
    [InlineData("arg0Item1, int arg0Item2", "arg0Item1, long arg0Item2")]
    [InlineData("arg0.@Limit, arg0.@Used", "arg0.@Used, arg0.@Limit")]
    [InlineData("result.Item1, result.Item2", "result.Item2, result.Item1")]
    [InlineData("arg0.@Allowed ? 1 : 0", "arg0.@Allowed ? 0 : 1")]
    [InlineData("result.Item4 != 0", "result.Item4 == 0")]
    [InlineData("arg0, arg1);", "arg1, arg0);")]
    [InlineData("arg0, arg1);", "(byte)arg0, arg1);")]
    [InlineData("pointer1 = arg1", "pointer1 = arg0")]
    [InlineData("arg1.Length < 0", "arg1.Length == 0")]
    [InlineData("pointer1 % 4", "pointer1 % 2")]
    [InlineData("pointer1 >> 56", "pointer1 >> 57")]
    [InlineData("(int*)pointer0, arg0.Length", "(int*)pointer1, arg0.Length")]
    [InlineData("(int*)pointer0, arg0.Length", "(int*)pointer0, arg1.Length")]
    [InlineData("return __zephyr_Gate_Ready", "if (!Gate_Ready(arg0)) { throw new global::System.ArgumentException(\"Loop\"); } return __zephyr_Gate_Ready")]
    public void RejectsChangesToTheCallOrTheAbi(string before, string after)
    {
        var error = Change(before, after);
        Assert.NotNull(error);
        Assert.Equal("ZPH5008", error.Code);
    }

    [Theory]
    [InlineData("arg0 < arg1", "arg0 = ")]
    [InlineData("arg0 < arg1", "arg0 + arg1")]
    [InlineData("arg0 < arg1", "global::Zephyr.Guard.Disjoint<int>(default, default)")]
    [InlineData("private static partial uint __zephyr_Gate_Choose", "private static partial int Missing(); private static partial uint __zephyr_Gate_Choose")]
    public void CannotHideCompilationErrorsBehindAnExpectedPartialImport(string before, string after) =>
        Assert.Equal("ZPH5004", Change(before, after)?.Code);

    [Fact]
    public void RejectsAnUnsafeGuardBeforeReachingTheImport()
    {
        var issue = Change("(arg0).Length > 0", "(arg0)[0] > 0");
        Assert.Equal("ZPH2005", issue?.Code);
    }
}
