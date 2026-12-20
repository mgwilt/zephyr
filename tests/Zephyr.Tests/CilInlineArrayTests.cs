using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Threading;
using Microsoft.CodeAnalysis;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class CilInlineArrayTests
{
    private const string Source = """
        using System;
        using Zephyr;
        static class Policy
        {
            [Pure, Total, NoAlloc]
            static verified int Pick(int value)
            {
                Span<int> mutable = [0, value];
                ReadOnlySpan<int> readOnly = [mutable[1], 0];
                return readOnly[0];
            }
        }
        """;

    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    [Theory]
    [InlineData("InlineArrayElementRef", 0, 0x02, 0x03)]
    [InlineData("InlineArrayAsSpan", 6, 0x03, 0x16)]
    [InlineData("InlineArrayAsReadOnlySpan", 11, 0x03, 0x16)]
    public void DoesNotTrustTheNameOfACompilerHelper(string name, int offset, int expected, int replacement) =>
        RejectEdit(Source, (pe, reader, bytes) =>
        {
            int start = MethodStart(pe, reader, bytes, name);
            Assert.Equal(expected, bytes[start + offset]);
            bytes[start + offset] = (byte)replacement;
        });

    [Fact]
    public void RejectsAnUnsafeConversionWithChangedGenericArguments() =>
        RejectEdit(Source, (pe, reader, bytes) =>
        {
            MethodSpecification cast = Enumerable.Range(1, reader.GetTableRowCount(TableIndex.MethodSpec))
                .Select(i => reader.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(i)))
                .Single(m => m.Method.Kind == HandleKind.MemberReference &&
                    reader.GetString(reader.GetMemberReference((MemberReferenceHandle)m.Method).Name) == "As");
            int address = BlobStart(pe, reader, bytes, cast.Signature);
            Assert.Equal("0A021E001E01", Convert.ToHexString(bytes, address, 6));
            bytes[address + 5] = 0;
        });

    [Fact]
    public void RejectsAChangedFieldCountWithTheOriginalTypeName() =>
        RejectEdit("""
            using System;
            static class Policy
            {
                static verified int Pick(int value)
                {
                    Span<int> table = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, value];
                    return table[16];
                }
            }
            """, (pe, reader, bytes) =>
            {
                TypeDefinition type = reader.TypeDefinitions.Select(reader.GetTypeDefinition)
                    .Single(t => reader.GetString(t.Name).StartsWith("<>y__InlineArray17", StringComparison.Ordinal));
                CustomAttribute length = reader.GetCustomAttribute(type.GetCustomAttributes().Single());
                int address = BlobStart(pe, reader, bytes, length.Value);
                Assert.Equal(17, bytes[address + 2]);
                bytes[address + 2] = 16;
            });

    [Theory]
    [InlineData(0x0A, 0x16, 0x18)] // Element zero becomes element two.
    [InlineData(0x1E, 0x18, 0x19)] // Span length two becomes three.
    public void ChecksBoundsEvenForTrustedHelperBodies(int offset, int expected, int replacement) =>
        RejectEdit(Source, (pe, reader, bytes) =>
        {
            int start = MethodStart(pe, reader, bytes, "Pick");
            Assert.Equal(expected, bytes[start + offset]);
            bytes[start + offset] = (byte)replacement;
        }, "ZPH2005");

    [Theory]
    [InlineData("int item = value; Span<int> a = new(ref item); item = 7; return a[0] + item;", "ZPH4001")]
    [InlineData("Span<int> a = new int[] { value }; return a[0];", "ZPH2007")]
    [InlineData("Span<int> a = [value]; a[0] = 0; return a[0];", "ZPH4002")]
    public void RejectsAnEscapedScalarAliasAllocationOrChangedResult(string replacement, string diagnostic)
    {
        const string Original = "Span<int> a = [value]; return a[0];";
        const string Program = "using System; using Zephyr; static class Policy { " +
            "[NoAlloc] static verified int Pick(int value) { " + Original + " } }";
        var verifier = new ZephyrVerifier();
        ZephyrCompilation source = Compile(Program);
        Assert.True(verifier.Verify(source, s_il).Success);
        using var output = new MemoryStream();
        var emission = Compile(Program.Replace(Original, replacement, StringComparison.Ordinal)).Compilation.Emit(output);
        Assert.True(emission.Success, string.Join(Environment.NewLine, emission.Diagnostics));
        var result = verifier.VerifyImage(source, [.. output.ToArray()]);
        Assert.Equal(diagnostic, Assert.Single(result.Diagnostics).Code);
        Assert.Empty(result.VerifiedImage);
    }

    private static ZephyrCompilation Compile(string source) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Policy.zcs", source)]);

    private static void RejectEdit(string source, Action<PEReader, MetadataReader, byte[]> edit, string code = "ZPH4001")
    {
        ZephyrCompilation input = Compile(source);
        var declarations = new Dictionary<IMethodSymbol, MethodContract>(SymbolEqualityComparer.Default);
        VerificationResult good = ZephyrVerifier.VerifyCore(input, s_il, [], CancellationToken.None, declarations: declarations);
        Assert.True(good.Success, string.Join(Environment.NewLine, good.Diagnostics));
        MethodContract method = Assert.Single(declarations.Values);
        string? key = Key(good.VerifiedImage);
        Assert.NotNull(key);

        byte[] bytes = good.VerifiedImage.ToArray();
        using (var pe = new PEReader(new MemoryStream(bytes)))
        {
            edit(pe, pe.GetMetadataReader(), bytes);
        }

        ImmutableArray<byte> changed = [.. bytes];
        Assert.NotEqual(key, Key(changed));
        VerificationResult rejected = new ZephyrVerifier().VerifyImage(input, changed);
        Assert.Equal(code, Assert.Single(rejected.Diagnostics).Code);
        Assert.Empty(rejected.VerifiedImage);

        string? Key(ImmutableArray<byte> assembly)
        {
            using var image = new CilImage(assembly, [method]);
            return image.ProofKey(method, CancellationToken.None);
        }
    }

    private static int BlobStart(PEReader pe, MetadataReader reader, byte[] bytes, BlobHandle blob)
    {
        int prefix = pe.PEHeaders.MetadataStartOffset + reader.GetHeapMetadataOffset(HeapIndex.Blob) +
            MetadataTokens.GetHeapOffset(blob);
        Assert.InRange(bytes[prefix], 1, 127);
        Assert.Equal(reader.GetBlobBytes(blob).Length, bytes[prefix]);
        return prefix + 1;
    }

    private static int MethodStart(PEReader pe, MetadataReader reader, byte[] bytes, string name)
    {
        MethodDefinition method = reader.MethodDefinitions.Select(reader.GetMethodDefinition)
            .Single(m => reader.GetString(m.Name) == name);
        int address = method.RelativeVirtualAddress;
        var section = pe.PEHeaders.SectionHeaders.Single(s =>
            address >= s.VirtualAddress && address < s.VirtualAddress + s.SizeOfRawData);
        int start = section.PointerToRawData + address - section.VirtualAddress;
        int header = (bytes[start] & 3) == 2 ? 1 : 4 * (bytes[start + 1] >> 4);
        Assert.True(header is 1 or 12);
        return start + header;
    }
}
