using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class StackBufferTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    [Theory]
    [InlineData("byte", "byte[] {1, 2, 3, 4}", "3")]
    [InlineData("int", "[] {0, 0, 0, 0}", "0")]
    [InlineData("long", "long[] {0, 1, -2, 16}", "-2")]
    [InlineData("byte", "byte[] {5, 5, 5}", "5")]
    [InlineData("int", "int[] {5, 4, i, 2, 1}", "i")]
    [InlineData("short", "short[] {1, 2, -3}", "-3")]
    public void ReadsTypedInitializers(string type, string initializer, string expected)
    {
        Pass($$"""
            [Total, NoAlloc, Pure]
            static verified {{type}} Select(int i)
                ensures result == {{expected}};
            {
                ReadOnlySpan<{{type}}> lookup = stackalloc {{initializer}};
                return lookup[2];
            }
            """, dialect: true, s_il);
    }

    [Fact]
    public void AcceptsAnEmptyStackSpan()
    {
        Pass("""
            static verified int Empty()
                ensures result == 0;
            {
                Span<byte> scratch = stackalloc byte[0];
                return scratch.Length;
            }
            """, dialect: true, s_il);
    }

    [Fact]
    public void FollowsInteriorSlicesAndStores()
    {
        Pass("""
            static verified int Sum(int i)
                requires i >= 2 && i <= 16;
                ensures result == 13;
            {
                Span<int> data = stackalloc int[i];
                data[0] = 6;
                data[1..].Fill(7);
                return data[0] + data[^1];
            }
            """, dialect: true, s_il);
    }

    [Theory]
    [InlineData("return data[1];")]
    [InlineData("data[1]++; return 0;")]
    [InlineData("data[1..].CopyTo(data); return 0;")]
    [InlineData("return Read(data);")]
    [InlineData("assert AllEqual(data, 7); return 0;")]
    [InlineData("assert ForAll(data, value => value == 7); return 0;")]
    public void RejectsAnUninitializedReadOrExposure(string use)
    {
        VerificationDiagnostic diagnostic = Fail("ZPH2015", $$"""
            static verified int Read(ReadOnlySpan<int> input)
                requires input.Length == 2;
                => input[1];

            static verified int F()
            {
                Span<int> data = stackalloc int[2];
                data[0] = 7;
                {{use}}
            }
            """, dialect: true);
        Assert.Contains("$index", diagnostic.Counterexample!.Keys);
    }

    [Fact]
    public void ShortConditionalCopiesDoNotInitializeTheDestination()
    {
        Fail("ZPH2015", """
            static verified int F(ReadOnlySpan<int> data)
            {
                Span<int> local = stackalloc int[4];
                data.TryCopyTo(local);
                return local[0];
            }
            """, dialect: true);
    }

    [Fact]
    public void RejectsNegativeLengthsAndOversizedByteCounts()
    {
        Fail("ZPH2005", "static verified int Size(int n) { Span<byte> b = stackalloc byte[n]; return b.Length; }", true);
        Fail("ZPH2005", "static verified int Size(int n) requires n > 0; { Span<long> b = stackalloc long[n]; return b.Length; }", true);
    }

    [Fact]
    public void InductivelyInitializesEachStackCell()
    {
        Pass("""
            [NoAlloc, Total]
            static verified void Ramp(Span<int> output)
                requires output.Length <= 64;
                modifies output;
                ensures ForAll(output, (i, value) => value == i);
            {
                Span<int> scratch = stackalloc int[output.Length];
                for (int i = 0; i < scratch.Length; i++)
                {
                    invariant ForAll(scratch[..i], (index, value) => index == value);
                    scratch[i] = i;
                }
                scratch.CopyTo(output);
            }
            """, dialect: true, s_il);
    }

    [Fact]
    public void DoesNotInitializeTheUnvisitedSuffix()
    {
        Fail("ZPH2015", """
            static verified int Partial(int n)
                requires n >= 0 && n < 16;
            {
                Span<int> scratch = stackalloc int[16];
                for (int i = 0; i < n; i++)
                {
                    scratch[i] = i;
                }
                return scratch[n];
            }
            """, dialect: true);
    }

    [Fact]
    public void RefusesStackAllocationInsideTheLoop()
    {
        Fail("ZPH1002", """
            static verified void Scratch(ReadOnlySpan<int> entries)
            {
                foreach (int entry in entries)
                {
                    Span<int> scratch = stackalloc int[1];
                    scratch[0] = entry;
                }
            }
            """, dialect: true);
        Fail("ZPH1002", """
            static verified void F()
            {
                for (int i = 0; i < 10; i++)
                {
                    Span<byte> local = stackalloc byte[10];
                    local.Clear();
                }
            }
            """, dialect: true);
    }

    [Theory]
    [InlineData("ReadOnlySpan<int> data = stackalloc[] { 142, 91, 10, 117 };")]
    [InlineData("ReadOnlySpan<int> data = [142, 91, 10, 117];")]
    [InlineData("ReadOnlySpan<byte> data = [142, 91, 10, 117];")]
    [InlineData("ReadOnlySpan<byte> data = \"REVIEW\"u8;")]
    [InlineData("ReadOnlySpan<byte> data = \"REVIEW\"u8;", 6)] // Compiler terminator.
    [InlineData("int[] data = [142, 91, 10, 117];")]
    [InlineData("int[] data = { 142, 91, 10, 117 };")]
    public void DetectsAnEditedDataFieldWithoutChangingAnyInstructions(string allocation, int offset = 0)
    {
        var source = Compile($$"""
            static verified int First()
            {
                {{allocation}}
                return data[0];
            }
            """);
        var verifier = new ZephyrVerifier();
        byte[] image = verifier.Verify(source, s_il).VerifiedImage.ToArray();
        using var pe = new PEReader(new MemoryStream(image));
        MetadataReader reader = pe.GetMetadataReader();
        int address = reader.FieldDefinitions.Select(h => reader.GetFieldDefinition(h).GetRelativeVirtualAddress())
            .Single(rva => rva != 0);
        SectionHeader section = pe.PEHeaders.SectionHeaders.Single(s =>
            address >= s.VirtualAddress && address < s.VirtualAddress + s.SizeOfRawData);
        image[section.PointerToRawData + address - section.VirtualAddress + offset] ^= 1;
        VerificationResult rejected = verifier.VerifyImage(source, ImmutableArray.Create(image));
        Assert.Equal("ZPH4002", Assert.Single(rejected.Diagnostics).Code);
        Assert.Empty(rejected.VerifiedImage);
    }

    [Fact]
    public void PrivateScratchBytesAreNotPartOfObservableBehavior()
    {
        ZephyrCompilation direct = Compile("""
            static verified void F(Span<byte> dst)
                requires dst.Length > 0;
                modifies dst;
                => dst[0] = 1;
            """);
        ZephyrCompilation staged = Compile("""
            static verified void F(Span<byte> dst)
                requires dst.Length > 0;
                modifies dst;
            {
                Span<byte> scratch = stackalloc byte[2];
                scratch[0] = 1;
                scratch[1] = 2;
                dst[0] = scratch[0];
            }
            """);
        var verifier = new ZephyrVerifier();
        Assert.True(verifier.Compare(direct, staged).Success);
        Assert.True(verifier.Compare(staged, direct).Success);
    }

    private static ZephyrCompilation Compile(string methods) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Stack.zcs", "using System; static class Scratch { " + methods + " }")]);
}
