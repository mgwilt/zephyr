using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class SpanCollectionTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    [Fact]
    public void AReadOnlyBorrowKeepsItsLiteralSnapshotWhenCopiedIntoCallerMemory()
    {
        const string Code = """
            [Total, NoAlloc, Pure]
            static verified ReadOnlySpan<byte> Payload(ReadOnlySpan<byte> frame)
                requires frame.Length >= 2;
                borrows frame[1..^1];
                => frame[1..^1];

            [Total, NoAlloc]
            static verified void Append(Span<byte> data)
                requires data.Length >= 4;
                modifies data[1..4];
                ensures data[0] == old(data[0]);
                ensures data[1..4].SequenceEqual("RUN"u8);
                ensures UnchangedFrom(data, 4);
            {
                ReadOnlySpan<byte> bytes = Payload("[RUN]"u8);
                bytes.CopyTo(data[1..]);
            }
            """;
        Pass(Code, true, s_il);
        Fail("ZPH2001", Code.Replace("[RUN]", "[RUM]"), true);
    }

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
    public void StaticAndInlineStoragePreserveBitsAndAliasing(string type, string edge) =>
        Pass($$"""
            [Total, Pure, NoAlloc]
            static verified {{type}} Pick(int index, {{type}} value)
                requires index >= 0 && index < 3;
                ensures result == (index == 1 ? value : {{edge}});
            {
                ReadOnlySpan<{{type}}> policy = [{{edge}}, ({{type}})0, {{edge}}];
                Span<{{type}}> scratch = [policy[0], policy[1], policy[2]];
                var middle = scratch[1..^1];
                middle[0] = value;
                assert policy[1] == 0;
                return scratch[index];
            }
            """, true, s_il);

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void ValidatesEveryCompilerStorageForm(OptimizationLevel optimization)
    {
        var document = SourceDocument.Parse("Tables.zcs", """
            using System;
            using Zephyr;
            enum Route : short { Stop = -1, Read = 2, Write = 4 }
            static class Tables
            {
                [Total, Pure, NoAlloc]
                static verified Route Pick(Route route)
                    ensures result == route;
                {
                    ReadOnlySpan<Route> policy = [Route.Read, Route.Write, Route.Stop];
                    ReadOnlySpan<Route> input = [route, policy[0]];
                    Span<Route> table = [policy[0], input[1], input[0], 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, route];
                    table[0] = policy[2];
                    assert table[0] == Route.Stop && table[^1] == route && table.Length == 17;
                    return table[2];
                }

                [Total, Pure, NoAlloc]
                static verified int Single(int value)
                    ensures result == value;
                {
                    ReadOnlySpan<int> none = [];
                    Span<int> empty = [];
                    ReadOnlySpan<int> immutable = [value];
                    Span<int> mutable = [value];
                    mutable[0] = 0;
                    assert none.IsEmpty && empty.IsEmpty && mutable[0] == 0;
                    return immutable[0];
                }

                [Total, Pure, NoAlloc]
                static verified byte Constant() ensures result == 9;
                {
                    ReadOnlySpan<byte> single = [9];
                    ReadOnlySpan<byte> prefix = [0, 9];
                    assert single[0] == prefix[^1];
                    return single[0];
                }
            }
            """);
        var input = ZephyrCompilation.Create([document], options: new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary, optimizationLevel: optimization, checkOverflow: true));
        VerificationResult result = new ZephyrVerifier().Verify(input, s_il);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DirectArgumentsHaveTheSameContentsInBothExecutions(bool includeQueries) =>
        Pass("""
            [Total, Pure, NoAlloc]
            static verified int First(Span<int> data)
                requires data.Length > 0;
                ensures result == data[0];
                => data[0];

            [Total, Pure, NoAlloc]
            static verified int Pick(int n) ensures result == n;
                => First([n, 0, n, 3]);

            [Total, Pure, NoAlloc]
            static verified int Unspecified(ReadOnlySpan<int> data)
                requires data.Length > 0;
                => data[^1];

            [Total, Pure, NoAlloc]
            static verified int Call() => Unspecified([4, 2]);
            """, true, s_il with { IncludeQueries = includeQueries });

    [Theory]
    [InlineData("ReadOnlySpan<byte> other = [1, 2, 3];")]
    [InlineData("ReadOnlySpan<byte> other = input;")]
    public void DoesNotAssumeConstantLiteralsHaveUniqueAddresses(string declaration) =>
        Fail("ZPH2008", $$"""
            [Pure, NoAlloc]
            static verified void Check(ReadOnlySpan<byte> input)
            {
                ReadOnlySpan<byte> table = [1, 2, 3];
                {{declaration}}
                assert Disjoint(table, other);
            }
            """, true);

    [Fact]
    public void DisjointAndOverlappingSlicesKeepTheirOrigin() =>
        Pass("""
            [Pure, NoAlloc]
            static verified void Check()
            {
                ReadOnlySpan<byte> table = [1, 2, 3];
                Span<byte> scratch = [1, 2, 3];
                assert Disjoint(table[..1], table[1..]);
                assert !Disjoint(table[..2], table[1..]);
                assert Disjoint<byte>(table, scratch);
                scratch.Clear();
                assert table[0] == 1 && scratch[0] == 0;
            }
            """, true, s_il);

    [Fact]
    public void AConstantTableCannotMasqueradeAsABorrowedInput() =>
        Fail("ZPH2014", """
            static verified ReadOnlySpan<int> Bad(ReadOnlySpan<int> input)
                borrows input;
                => [1, 2];
            """, true);

    [Theory]
    [InlineData("Span<int> copy = [..data];")]
    [InlineData("ReadOnlySpan<int> copy = [1, ..data, 2];")]
    public void ASpreadRequiresAllocationPermission(string declaration) =>
        Fail("ZPH2007", $$"""
            [NoAlloc]
            static verified int Count(int[] data)
                requires data != null;
            {
                {{declaration}}
                return copy.Length;
            }
            """, true);

    [Fact]
    public void ASpreadProducesAnIndependentCopy() =>
        Pass("""
            [Total, Pure]
            static verified int Read(int[] data)
                requires data != null && data.Length > 0 && data.Length < 128;
                ensures result == data[0];
            {
                Span<int> writable = [1, ..data, 2];
                ReadOnlySpan<int> copy = [..writable];
                writable.Clear();
                return copy[1];
            }
            """, true, s_il);

    [Fact]
    public void ChecksContentBeforeAndAfterWritesInALoop() =>
        Pass("""
            [Total, NoAlloc]
            static verified int Fill(Span<int> output)
                modifies output;
                ensures result == 7;
            {
                ReadOnlySpan<int> costs = [1, 4, 7];
                int i = 0;
                while (i < output.Length)
                {
                    invariant 0 <= i && i <= output.Length;
                    decreases output.Length - i;

                    output[i] = costs[0];
                    i++;
                }
                return costs[2];
            }
            """, true, s_il);

    [Fact]
    public void RefusesToReadAnElementOutsideTheLiteral() =>
        Fail("ZPH2005", """
            static verified int Bad(int index)
            {
                ReadOnlySpan<int> costs = [1, 4, 7];
                return costs[index];
            }
            """, true);
}
