using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class OwnershipTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    [Fact]
    public void TransfersAcrossNamesWithNoRuntimeMarker()
    {
        VerificationResult result = Pass("""
            [Total, NoAlloc]
            static verified void Frame(exclusive Span<byte> packet)
                requires packet.Length > 0;
                ensures packet[0] == 10 && UnchangedFrom(packet, 1);
            {
                move var first = packet;
                move Span<byte> next = first;
                next[0] = 10;
            }
            """, dialect: true, s_il);
        Assert.NotNull(result.Methods.Single().CilSha256);
        using var pe = new PEReader(result.VerifiedImage);
        MetadataReader reader = pe.GetMetadataReader();
        Assert.DoesNotContain(reader.MemberReferences.Select(h => reader.GetString(reader.GetMemberReference(h).Name)),
            name => name is "Borrow" or "Move");
    }

    [Theory]
    [InlineData("return data.Length;")]
    [InlineData("return data[0];")]
    [InlineData("data.Clear(); return 1;")]
    [InlineData("var copy = data; return copy.Length;")]
    [InlineData("return data[..1].Length;")]
    public void RejectsEveryUseOfTheMovedBinding(string statement)
    {
        VerificationDiagnostic error = Fail("ZPH2016", $$"""
            static verified int F(exclusive Span<byte> data)
                requires data.Length > 0;
            {
                move var dest = data;
                {{statement}}
            }
            """, dialect: true);
        Assert.Equal(error.Location.Line - 1, error.Related!.Line);
    }

    [Fact]
    public void TracksMovesAcrossBranchesAndAllowsAReplacement()
    {
        Pass("""
            static verified int Len(Span<int> data, bool consume)
                ensures result == data.Length;
            {
                if (consume)
                {
                    move var current = data;
                    data = default;
                    assert data.Length == 0;
                    return data.Length + current.Length;
                }

                return data.Length;
            }
            """, dialect: true);

        Fail("ZPH2016", """
            static verified int Len(Span<int> data, bool consume)
            {
                if (consume) { move var current = data; }
                return data.Length;
            }
            """, dialect: true);
    }

    [Fact]
    public void ChecksAliasesOfLocalsAndOtherArguments()
    {
        const string Method = """
            static verified int Size(Span<byte> data, ReadOnlySpan<byte> other)
            {
                move var owned = data;
                return owned.Length;
            }
            """;
        Assert.NotNull(Fail("ZPH2016", Method, dialect: true).Counterexample);
        Pass(Method.Replace("Size(Span", "Size(exclusive Span"), dialect: true, s_il);

        Fail("ZPH2016", """
            static verified void F(exclusive Span<int> data)
                requires data.Length > 0;
            {
                var prior = data[..1];
                move var owned = data;
                prior[0] = 5;
            }
            """, dialect: true);
        Pass("""
            static verified void F(exclusive Span<int> data)
                requires data.Length > 0;
            {
                { var prior = data[..1]; prior[0] = 5; }
                move var owned = data;
                owned[0] = 6;
            }
            """, dialect: true, s_il);
    }

    [Fact]
    public void AppliesToErasedOrdinaryCSharpAndArrayCopies()
    {
        Pass("""
            [Verified] static void Transfer([Exclusive] int[] values)
            {
                Requires(values != null && values.Length > 0);
                Ensures(values[0] == 9);
                var owner = values;
                Move(owner);
                Span<int> output = owner;
                Borrow(output);
                output[0] = 9;
            }
            """, options: s_il);
        Fail("ZPH2017", """
            [Verified] static int Snapshot([Exclusive] int[] values)
            {
                Requires(values != null);
                Span<int> writer = values;
                Borrow(writer);
                return values[..].Length;
            }
            """);
    }

    [Theory]
    [InlineData("data[0] = 0;")]
    [InlineData("int b = data[0];")]
    [InlineData("var b = data[..1]; b.Clear();")]
    [InlineData("data.Fill(0);")]
    [InlineData("data.CopyTo(writer);")]
    [InlineData("foreach (byte item in data) { }")]
    [InlineData("borrow Span<byte> other = data[1..];")]
    [InlineData("borrow ReadOnlySpan<byte> other = data;")]
    [InlineData("writer = data[1..];")]
    [InlineData("var alias = writer[..];")]
    [InlineData("data = writer;")]
    public void WritableBorrowExcludesCompetingReadsWritesAndEscapes(string body)
    {
        var error = Fail("ZPH2017", $$"""
            static verified void Edit(exclusive Span<byte> data)
                requires data.Length >= 2;
            {
                borrow var writer = data;
                {{body}}
            }
            """, dialect: true);
        Assert.True(error.Location.Line > 0);
    }

    [Fact]
    public void SharedReadersCoexistButBlockOverlappingWrites()
    {
        const string Method = """
            static verified int F(exclusive Span<int> data)
                requires data.Length >= 2;
                ensures result == old(data[0]);
            {
                borrow ReadOnlySpan<int> a = data[..1];
                borrow ReadOnlySpan<int> b = data;
                assert a[0] == b[0];
                return data[0];
            }
            """;
        Pass(Method, dialect: true, s_il);
        Fail("ZPH2017", Method.Replace("return data", "data[1] = 0; return data"), dialect: true);
    }

    [Fact]
    public void LargeNestedPermissionsDoNotWrapPastTheFrame()
    {
        const string Input = """
            static verified void Frame(Span<int> data, int start, int count, int index)
                requires start >= 0 && start <= data.Length;
                requires count > 0 && count <= data.Length - start;
                requires index >= 0 && index < count;
                modifies data.Slice(start, count);
            {
                data[start + index] = 5;
            }
            """;
        Pass(Input, dialect: true, s_il);
        Fail("ZPH2011", Input.Replace("count <= data", "count < data")
            .Replace("start + index", "start + count"), dialect: true);
        Fail("ZPH2011", Input.Replace("start >= 0", "start > 0")
            .Replace("start + index", "start - 1"), dialect: true);
    }

    [Fact]
    public void ProvesSeparationForVariableSplitsAndRestoresAccess()
    {
        const string Method = """
            static verified void Split(exclusive Span<int> data, int split)
                requires split > 0 && split < data.Length;
                ensures data[0] == 1 && data[split] == 2;
            {
                {
                    borrow var left = data[..split];
                    borrow var right = data[split..];
                    left[0] = 1;
                    right[0] = 2;
                }
                data[split] = data[split];
            }
            """;
        Pass(Method, dialect: true, s_il);
        Assert.NotNull(Fail("ZPH2017", Method.Replace("data[split..]", "data[(split - 1)..]"), dialect: true).Counterexample);
    }

    [Fact]
    public void ChecksOwnershipAcrossCallsAndDerivedViews()
    {
        const string Helpers = """
            static verified int Read(ReadOnlySpan<int> data)
                requires data.Length > 0;
                ensures result == data[0];
                => data[0];
            static verified void Set(Span<int> data)
                requires data.Length > 0;
                modifies data[..1];
            { data[0] = 3; }
            """;
        const string Caller = """
            static verified int Call(exclusive Span<int> data)
                requires data.Length > 1;
            {
                borrow Span<int> output = data[..1];
                Set(output);
                return Read(data[1..]);
            }
            """;
        Pass(Helpers + Caller, dialect: true, s_il);
        Fail("ZPH2017", Helpers + Caller.Replace("Read(data[1..])", "Read(data)"), dialect: true);
        Fail("ZPH2017", Helpers + Caller.Replace("Span<int> output", "ReadOnlySpan<int> output")
            .Replace("Set(output)", "Set(data)"), dialect: true);
    }

    [Fact]
    public void BorrowsEndOnBreakAndContinue()
    {
        Pass("""
            static verified void F(exclusive Span<byte> data)
                requires data.Length >= 2;
            {
                for (int i = 0; i < 2; i++)
                {
                    borrow var cell = data.Slice(i, 1);
                    cell[0] = 0;
                    if (i == 0) continue;
                    break;
                }

                data.Clear();
            }
            """, dialect: true);
    }

    [Fact]
    public void DoesNotInventWritePermissionOrNewInitialization()
    {
        Fail("ZPH2011", """
            static verified void Invalid(Span<int> data)
            {
                borrow var writable = data;
            }
            """, dialect: true);
        Fail("ZPH2015", """
            static verified int Invalid()
            {
                Span<int> local = stackalloc int[2];
                move var buffer = local;
                borrow ReadOnlySpan<int> reader = buffer;
                return reader[0];
            }
            """, dialect: true);
    }

    [Fact]
    public void RequiresTheRightDeclarationAndBinding()
    {
        Fail("ZPH1003", """
            [Verified] static int F(Span<int> data)
            {
                var x = data;
                var n = 1;
                Borrow(x);
                return n;
            }
            """);
        Fail("ZPH2016", "static verified void F(Span<byte> b) { move var dest = b[..]; }", dialect: true);
        Fail("ZPH2017", "static verified void F(int b) { borrow var dest = b; }", dialect: true);
        Fail("ZPH2016", """
            static verified void F(Span<int> data)
            {
                for (int i = 0; i < 2; i++) { move var owned = data; }
            }
            """, dialect: true);
        Fail("ZPH2017", """
            static verified ReadOnlySpan<int> Return(ReadOnlySpan<int> data)
                borrows data;
            {
                borrow var reader = data;
                return reader;
            }
            """, dialect: true);
    }

    [Fact]
    public void KeepsContextualIdentifiers()
    {
        const string Source = "static class Example { static int F(int move) { int borrow = move; borrow += move; return borrow; } }";
        Assert.Equal(Source, SourceDocument.Parse("Example.zcs", Source).Tree.ToString());
    }
}
