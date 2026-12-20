using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class ArrayInitializerTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    [Theory]
    [InlineData("sbyte", "sbyte.MinValue")]
    [InlineData("byte", "byte.MaxValue")]
    [InlineData("short", "short.MinValue")]
    [InlineData("ushort", "ushort.MaxValue")]
    [InlineData("char", "'Ω'")]
    [InlineData("int", "int.MinValue")]
    [InlineData("uint", "uint.MaxValue")]
    [InlineData("long", "long.MinValue")]
    [InlineData("ulong", "ulong.MaxValue")]
    public void ExactLittleEndianDataAndRuntimeReplacements(string type, string edge) =>
        Pass($$"""
            [Total, Pure]
            static verified {{type}} Pick(int i, {{type}} patch)
                requires i >= 0 && i < 5;
                ensures result == (i == 3 ? patch : {{edge}});
            {
                {{type}}[] table = [{{edge}}, {{edge}}, {{edge}}, patch, {{edge}}];
                return table[i];
            }
            """, true, s_il);

    [Theory]
    [InlineData("int[] table = new int[4] { 7, 0, n, -3 };")]
    [InlineData("int[] table = new int[] { 7, 0, n, -3 };")]
    [InlineData("var table = new[] { 7, 0, n, -3 };")]
    [InlineData("int[] table = { 7, 0, n, -3 };")]
    [InlineData("int[] table = [7, 0, n, -3];")]
    public void InitializersRetainSourceOrderAndAreWritable(string declaration) =>
        Pass($$"""
            [Total, Pure]
            static verified int Read(int n)
                ensures result == n;
            {
                {{declaration}}
                assert table.Length == 4 && table[0] == 7 && table[1] == 0 && table[3] == -3;
                table[0] = table[2];
                return table[0];
            }
            """, true, s_il);

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void ChecksMultipleSpreadsAndEnumTablesInBothBuilds(OptimizationLevel level)
    {
        var source = SourceDocument.Parse("Dispatch.zcs", """
            using System;
            using Zephyr;
            enum Route : short { Stop = -1, Read = 1, Write = 2 }
            static class Dispatch
            {
                [Total, Pure]
                static verified Route First(Route[] a, Route[] b)
                    requires a != null && b != null && a.Length < 128 && b.Length > 0 && b.Length < 128;
                    ensures result == b[0];
                {
                    Route[] table = [..a, ..b];
                    return table[a.Length];
                }

                [Total, Pure]
                static verified Route Last()
                    ensures result == Route.Stop;
                {
                    Route[] table = [Route.Read, Route.Write, Route.Read, Route.Stop];
                    return table[^1];
                }
            }
            """);
        var compilation = ZephyrCompilation.Create([source], options: new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary, optimizationLevel: level, checkOverflow: true));
        VerificationResult result = new ZephyrVerifier().Verify(compilation, s_il);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }

    [Theory]
    [InlineData("[..data]")]
    [InlineData("[..data.AsSpan()]")]
    [InlineData("[..new ReadOnlySpan<int>(data)]")]
    [InlineData("new ReadOnlySpan<int>(data).ToArray()")]
    [InlineData("data.AsSpan().ToArray()")]
    [InlineData("System.Linq.Enumerable.ToArray(data)")]
    public void CopyIsIndependentOfLaterChanges(string expansion) =>
        Pass($$"""
            [Total]
            static verified int Copy(int[] data)
                requires data != null && data.Length > 0;
                modifies data.AsSpan();
                ensures result == old(data[0]) && data[0] == 0;
            {
                int[] copy = {{expansion}};
                assert copy != data && copy.Length == data.Length;
                data.AsSpan().Clear();
                return copy[0];
            }
            """, true, s_il);

    [Fact]
    public void ConstructorHonorsNamedArgumentsAndAliasesTheOriginalArray() =>
        Pass("""
            [Total, NoAlloc]
            static verified int Change(int[] data, int i, int value)
                requires data != null && i >= 0 && i < data.Length;
                modifies data.AsSpan(i, 1);
                ensures result == value && data[i] == value;
            {
                Span<int> window = new(data, length: 1, start: i);
                ReadOnlySpan<int> observer = new ReadOnlySpan<int>(data);
                window[0] = value;
                return observer[i];
            }
            """, true, s_il);

    [Fact]
    public void NullAtZeroIsAnEmptySpan() =>
        Pass("""
            [Total, NoAlloc, Pure]
            static verified bool Empty()
                ensures result;
            {
                Span<int> first = new Span<int>(null);
                ReadOnlySpan<int> second = new(null, 0, 0);
                return first.IsEmpty && second.Length == 0;
            }
            """, true, s_il);

    [Fact]
    public void EmptyCollectionsCanBeCachedAndExplicitAllocationsAreFresh()
    {
        Pass("""
            [Total, Pure]
            static verified bool Check()
                ensures result;
            {
                int[] empty = [];
                int[] cached = Array.Empty<int>();
                return empty != null && empty.Length == 0 && cached == Array.Empty<int>() &&
                    cached != new int[0] && new int[0] != new int[] { };
            }
            """, true, s_il);
        Fail("ZPH2001", """
            static verified bool Different(int[] items)
                requires items != null;
                ensures result;
            {
                int[] copy = [..items];
                return copy != items;
            }
            """, true);
    }

    [Theory]
    [InlineData("[..data]")]
    [InlineData("[3, ..data, 4]")]
    [InlineData("data.ToArray()")]
    public void RejectsCopyOfUninitializedStorage(string expression) =>
        Fail("ZPH2015", $$"""
            static verified int Read()
            {
                Span<int> data = stackalloc int[2];
                data[1] = 1;
                int[] copy = {{expression}};
                return copy.Length;
            }
            """, true);

    [Fact]
    public void SpreadCannotReadBehindAWriter() =>
        Fail("ZPH2017", """
            static verified int Read(Span<int> data)
                requires data.Length == 1;
                modifies data;
            {
                borrow var writer = data;
                int[] copy = [1, ..data];
                return copy.Length;
            }
            """, true);

    [Theory]
    [InlineData("[..data]", "ZPH2006")]
    [InlineData("[3, ..data, 4]", "ZPH2006")]
    [InlineData("System.Linq.Enumerable.ToArray(data)", "ZPH2006")]
    [InlineData("new Span<int>(data, 1, 0).ToArray()", "ZPH2005")]
    public void RejectsNullArrayOrInvalidSlice(string expression, string code) =>
        Fail(code, $$"""
            static verified int Read(int[]? data)
            {
                int[] copy = {{expression}};
                return copy.Length;
            }
            """, true);

    [Theory]
    [InlineData("[..data]", int.MaxValue)]
    [InlineData("[0, ..data]", int.MaxValue)]
    [InlineData("[..data, ..data, ..data]", 1_431_655_766)] // Three copies wrap to two in 32 bits.
    [InlineData("data.ToArray()", int.MaxValue)]
    public void ChecksLengthBeforeAnyNarrowing(string expression, int length) =>
        Fail("ZPH2005", $$"""
            static verified int Copy(ReadOnlySpan<byte> data)
                requires data.Length == {{length}};
            {
                byte[] copy = {{expression}};
                return copy.Length;
            }
            """, true);

    [Theory]
    [InlineData("[]")]
    [InlineData("[1, 2]")]
    [InlineData("[..data]")]
    [InlineData("new byte[] { 1 }")]
    [InlineData("data.AsSpan().ToArray()")]
    [InlineData("System.Linq.Enumerable.ToArray(data)")]
    public void AllocationEffectsCannotBeHidden(string expression) =>
        Fail("ZPH2007", $$"""
            [NoAlloc]
            static verified int Copy(byte[] data)
                requires data != null;
            {
                byte[] copy = {{expression}};
                return copy.Length;
            }
            """, true);

    [Theory]
    [InlineData("long[] table = [..values];")]
    [InlineData("System.Collections.Generic.List<int> table = [1, 2, 3];")]
    [InlineData("int[][] table = [[1], [2]];")]
    public void RejectsElementConversionCollectionBuildersAndJaggedArrays(string statement) =>
        Fail("ZPH1002", $$"""
            static verified int Unsupported(int[] values)
                requires values != null;
            {
                {{statement}}
                return table[0] == default ? 1 : 0;
            }
            """, true);
}
