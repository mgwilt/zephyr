using System;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class SpanComparisonTests : VerificationTest
{
    private const string Exact = """
        [Total, Pure, NoAlloc]
        static verified bool Match(ReadOnlySpan<byte> name)
            ensures result == name.SequenceEqual("read"u8);
            => name is [114, 101, 97, 100];
        """;

    private static ZephyrCompilation Compile(string subject, OptimizationLevel optimization = OptimizationLevel.Release) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Test.zcs",
            "using System; using Zephyr; using static Zephyr.Contract; public static partial class C { " + subject + " }")],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: optimization, checkOverflow: true));

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void ChecksElementBoundariesAndLiteralContracts(OptimizationLevel optimization)
    {
        var input = Compile(Exact + """
            [Total, NoAlloc, Pure]
            static verified int Reading(ReadOnlySpan<byte> name)
                requires name.StartsWith("re"u8 + "ad."u8);
                ensures name.Length >= 5 && name[4] == 46 && result == 100;
                => name[3];

            [Total, NoAlloc, Pure]
            static verified bool Ends(ReadOnlySpan<byte> value)
                ensures result == value.EndsWith("é\n"u8);
                => value.Length >= 3 && value[^3] == 0xC3 && value[^2] == 0xA9 && value[^1] == 10;

            [Total, NoAlloc, Pure]
            static verified bool Stack(ReadOnlySpan<byte> value)
                ensures result == value.SequenceEqual("\0\0"u8);
            {
                Span<byte> words = stackalloc byte[2];
                words.Clear();
                return words.SequenceEqual(value);
            }
            """, optimization);
        var result = new ZephyrVerifier().Verify(input, new() { CheckIntermediateLanguage = true });
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }

    [Theory]
    [InlineData("byte")]
    [InlineData("sbyte")]
    [InlineData("ushort")]
    [InlineData("short")]
    [InlineData("char")]
    [InlineData("int")]
    [InlineData("uint")]
    [InlineData("long")]
    [InlineData("ulong")]
    public void MatchesExactlyTheSelectedWindow(string type) =>
        Pass($$"""
            [Total, NoAlloc, Pure]
            static verified bool Same(Span<{{type}}> input, ReadOnlySpan<{{type}}> pattern)
                ensures result == (input.Length == pattern.Length && PrefixEquals(input, pattern));
                => input.SequenceEqual(pattern);

            [Total, NoAlloc, Pure]
            static verified bool Prefix(ReadOnlySpan<{{type}}> input, ReadOnlySpan<{{type}}> pattern)
                ensures result == PrefixEquals(input, pattern);
                => MemoryExtensions.StartsWith(value: pattern, span: input);

            [Total, NoAlloc, Pure]
            static verified bool Suffix(ReadOnlySpan<{{type}}> input, ReadOnlySpan<{{type}}> pattern)
                ensures result == (input.Length >= pattern.Length &&
                    PrefixEquals(input[(input.Length - pattern.Length)..], pattern));
                => input.EndsWith(pattern);

            [Total, NoAlloc, Pure]
            static verified bool Both(ReadOnlySpan<{{type}}> data, {{type}} item)
                ensures result == (data.Length > 0 && data[0] == item && data[^1] == item);
                => data.StartsWith(item) && data.EndsWith(item);
            """, true, new() { CheckIntermediateLanguage = true });

    [Fact]
    public void ReadsOnlyTheRequiredCellsAfterCheckingTheLengths()
    {
        const string Code = """
            static verified bool Check()
                ensures result;
            {
                Span<int> items = stackalloc int[3];
                items[2] = 4;
                ReadOnlySpan<int> pattern = [4];
                assert !PrefixEquals(pattern, items);
                return items.EndsWith(pattern) && !items.SequenceEqual(pattern) && !pattern.StartsWith(items);
            }
            """;
        Pass(Code, true, new() { CheckIntermediateLanguage = true });
        Fail("ZPH2015", Code.Replace("items.EndsWith", "items.StartsWith"), true);
        Fail("ZPH2015", Code.Replace("items.EndsWith(pattern)", "items.StartsWith(4)"), true);
    }

    [Fact]
    public void ReadOutsideTheBorrowedRegionIsAllowed()
    {
        const string Code = """
            static verified bool Match(Span<int> data, int item)
                requires data.Length >= 2;
                modifies data[..1];
            {
                borrow var first = data[..1];
                return data.EndsWith(item);
            }
            """;
        Pass(Code, true, new() { CheckIntermediateLanguage = true });
        Fail("ZPH2017", Code.Replace("EndsWith", "StartsWith"), true);
    }

    [Fact]
    public void RetainsOldBytesAfterWritingThroughAnAlias() =>
        Pass("""
            static verified bool Consume(Span<byte> data)
                requires data.Length >= 1;
                modifies data[..1];
                ensures result == old(data.StartsWith("!"u8));
                ensures data.StartsWith((byte)0);
            {
                bool match = data.StartsWith((byte)'!');
                data[0] = 0;
                return match;
            }
            """, true, new() { CheckIntermediateLanguage = true });

    [Fact]
    public void PrefixAcceptanceProducesATrailingByteCounterexample()
    {
        var error = Fail("ZPH2001", Exact.Replace("name is [114, 101, 97, 100]", "name.StartsWith(\"read\"u8)"), true);
        var witness = error.Counterexample;
        Assert.NotNull(witness);
        Assert.True(int.Parse(witness["name.Length"], CultureInfo.InvariantCulture) > 4);
        Assert.Equal("114", witness["name[0]"]);
        Assert.Equal("100", witness["name[3]"]);
    }

    [Theory]
    [InlineData("StartsWith")]
    [InlineData("EndsWith")]
    public void RejectsTheWrongFrameworkCallEvenWithoutPostconditions(string operation)
    {
        const string Code = """
            static verified bool Match(ReadOnlySpan<byte> name) => name.SequenceEqual("read"u8);
            """;
        using var stream = new MemoryStream();
        Assert.True(Compile(Code.Replace("SequenceEqual", operation)).Compilation.Emit(stream).Success);
        var result = new ZephyrVerifier().VerifyImage(Compile(Code), ImmutableArray.Create(stream.ToArray()));
        Assert.Empty(result.VerifiedImage);
        Assert.Contains(result.Diagnostics, d => d.Code == "ZPH4002");
    }

    [Fact]
    public void RejectsUserDefinedExtensionsWithTheSameName() =>
        Fail("ZPH1006", """
            public static bool SequenceEqual(this ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => true;
            static verified bool Match(ReadOnlySpan<byte> a) => SequenceEqual(a, "read"u8);
            """, true);

    [Fact]
    public void ReusesOnlyUnchangedComparisonBodies()
    {
        const string Code = """
            static verified bool Check(ReadOnlySpan<byte> name) => name.EndsWith("read"u8);
            """;
        var session = new VerificationSession();
        var options = new VerificationOptions { CheckIntermediateLanguage = true };
        Assert.True(session.Verify(Compile(Code), options).Success);
        Assert.True(Assert.Single(session.Verify(Compile(Code), options).Methods).Reused);
        foreach (string edit in new[] { Code.Replace("EndsWith", "StartsWith"), Code.Replace("read", "edit") })
        {
            var result = session.Verify(Compile(edit), options);
            Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
            Assert.False(Assert.Single(result.Methods).Reused);
        }
    }
}
