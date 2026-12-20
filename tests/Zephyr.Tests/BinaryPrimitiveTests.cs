using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class BinaryPrimitiveTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    private static ZephyrCompilation Compile(string body, OptimizationLevel level = OptimizationLevel.Release) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Fields.zcs", $$"""
            using System;
            using Zephyr;
            using static Zephyr.Contract;
            using static System.Buffers.Binary.BinaryPrimitives;
            public static partial class Fields
            {
                {{body}}
            }
            """)], options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: level, checkOverflow: true));

    private static VerificationResult Verify(string body, VerificationOptions? options = null,
        OptimizationLevel level = OptimizationLevel.Release)
    {
        var result = new ZephyrVerifier().Verify(Compile(body, level), options ?? s_il);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return result;
    }

    [Theory]
    [InlineData("Int16", 2)]
    [InlineData("UInt16", 2)]
    [InlineData("Int32", 4)]
    [InlineData("UInt32", 4)]
    [InlineData("Int64", 8)]
    [InlineData("UInt64", 8)]
    public void EveryOverloadAgreesWithItsIndividualBytes(string type, int count)
    {
        // Specify each byte separately so a symmetric error in read and
        // write order cannot pass just by round-tripping the original value.
        string Methods(string order, string other)
        {
            string bytes = string.Join("\n", Enumerable.Range(0, count).Select(i =>
            {
                int shift = (order == "Big" ? count - i - 1 : i) * 8;
                return $"ensures dst[{i + 1}] == unchecked((byte)(value >> {shift}));";
            }));
            return $$"""
                [NoAlloc, Total]
                static verified void Put{{order}}(Span<byte> dst, {{type}} value)
                    requires dst.Length >= {{count + 1}};
                    modifies dst.Slice(1, {{count}});
                    ensures dst[0] == old(dst[0]) && UnchangedFrom(dst, {{count + 1}});
                    ensures Read{{type}}{{order}}Endian(dst[1..]) == value;
                    ensures Read{{type}}{{other}}Endian(dst[1..]) == ReverseEndianness(value);
                    {{bytes}}
                    => Write{{type}}{{order}}Endian(dst[1..], value);

                [NoAlloc, Total]
                static verified bool TryPut{{order}}(Span<byte> dst, {{type}} value)
                    modifies dst;
                    ensures result == (dst.Length >= {{count}});
                    ensures !result || Read{{type}}{{order}}Endian(dst) == value;
                    ensures UnchangedFrom(dst, result ? {{count}} : 0);
                    => TryWrite{{type}}{{order}}Endian(dst, value);

                [NoAlloc, Total, Pure]
                static verified {{type}} TryGet{{order}}(ReadOnlySpan<byte> src)
                    ensures result == (src.Length < {{count}} ? 0 : Read{{type}}{{order}}Endian(src));
                {
                    {{type}} field = 1;
                    bool ok = TryRead{{type}}{{order}}Endian(src, out field);
                    assert ok == (src.Length >= {{count}});
                    return field;
                }
                """;
        }

        string methods = Methods("Big", "Little") + "\n" + Methods("Little", "Big");
        Verify(methods, new() { NativeTarget = NativeTarget.LinuxArm64 });
        Verify(methods, new() { NativeTarget = NativeTarget.LinuxX64 });
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void TryReadBindsALocalOrDiscardAndNarrowReadsPreserveSignedness(OptimizationLevel level) =>
        Verify("""
            static verified bool Valid(ReadOnlySpan<byte> src)
                ensures result == (src.Length >= 4);
                => TryReadUInt32LittleEndian(src, out _);
            static verified int Signed(ReadOnlySpan<byte> src)
                ensures result == (src.Length < 2 ? -1 : unchecked((short)((src[0] << 8) | src[1])));
            {
                if (!TryReadInt16BigEndian(value: out var n, source: src)) return -1;
                return n;
            }
            static verified int Id(sbyte a, byte b)
                ensures result == a - b;
                => ReverseEndianness(a) - ReverseEndianness(b);
            """, level: level);

    [Fact]
    public void ShortTryOperationsDoNotAccessUninitializedOrReadOnlyStorage() =>
        Verify("""
            [Pure, NoAlloc, Total]
            static verified long Short(Span<byte> src)
                requires src.Length < 8;
                ensures result == 0 && UnchangedFrom(src, 0);
            {
                bool written = TryWriteInt64BigEndian(src, -1);
                assert !written;
                Span<byte> scratch = stackalloc byte[7];
                TryReadInt64LittleEndian(scratch, out var value);
                return value;
            }
            [Pure, NoAlloc, Total]
            static verified uint RoundTrip(uint n)
                ensures result == n;
            {
                Span<byte> scratch = stackalloc byte[8];
                bool ok = TryWriteUInt32BigEndian(scratch, n);
                assert ok;
                return ReadUInt32BigEndian(scratch);
            }
            """);

    [Fact]
    public void ReadsSeeOverlappingWritesAndOldSnapshots() =>
        Verify("""
            static verified void Edit(Span<byte> data)
                requires data.Length >= 5;
                modifies data[1..5];
                ensures ReadUInt32LittleEndian(data[1..]) == old(ReadUInt32BigEndian(data));
                ensures data[0] == old(data[0]);
                ensures UnchangedFrom(data, 5);
                => WriteUInt32LittleEndian(value: ReadUInt32BigEndian(data), destination: data[1..]);
            """);

    [Theory]
    [InlineData("ZPH2005", "static verified int F(ReadOnlySpan<byte> s) requires s.Length >= 3; => ReadInt32BigEndian(s);")]
    [InlineData("ZPH2005", "static verified void F(Span<byte> s) requires s.Length >= 8; modifies s; => WriteUInt64LittleEndian(s[1..], 4);")]
    [InlineData("ZPH2011", "static verified bool F(Span<byte> s) => TryWriteUInt16LittleEndian(s, 1);")]
    [InlineData("ZPH2011", "static verified void F(Span<byte> s) requires s.Length >= 4; modifies s[..3]; => WriteUInt32LittleEndian(s, 0);")]
    [InlineData("ZPH2015", "static verified int F() { Span<byte> s = stackalloc byte[4]; WriteInt16BigEndian(s, 0); return ReadInt32BigEndian(s); }")]
    [InlineData("ZPH2017", "static verified int F(exclusive Span<byte> s) requires s.Length >= 4; { borrow var b = s[3..]; return ReadInt32LittleEndian(s); }")]
    [InlineData("ZPH2017", "static verified bool F(exclusive Span<byte> s) { borrow ReadOnlySpan<byte> b = s; return TryWriteInt32LittleEndian(s, 8); }")]
    [InlineData("ZPH2019", "static verified int F(ReadOnlySpan<byte> s) { refined int x = 1 where x > 0; TryReadInt32BigEndian(s, out x); return x; }")]
    [InlineData("ZPH1002", "static verified bool F(Span<byte> s) modifies s; ensures TryWriteUInt16LittleEndian(s, 1); => true;")]
    [InlineData("ZPH1002", "static verified bool F(Span<byte> s) modifies s; => s.Length > 0 && TryWriteUInt16LittleEndian(s, 1);")]
    [InlineData("ZPH1002", "static verified bool F(ReadOnlySpan<byte> s, int value) => TryReadInt32BigEndian(s, out value);")]
    public void EnforcesLengthEffectsLoansAndErasure(string code, string body)
    {
        var result = new ZephyrVerifier().Verify(Compile(body));
        Assert.Contains(result.Diagnostics, d => d.Code == code);
    }

    [Fact]
    public void LoopHeadsForgetWritesAndOutLocals()
    {
        foreach (string access in new[] { "ReadInt32LittleEndian(data)", "x" })
        {
            var result = new ZephyrVerifier().Verify(Compile($$"""
                static verified int Loop(Span<byte> data)
                    requires data.Length >= 4 && ReadInt32LittleEndian(data) == 0;
                    modifies data;
                    ensures result == 0;
                {
                    int x = 0;
                    for (int i = 0; i < 1; i++)
                    {
                        WriteInt32LittleEndian(data, 1);
                        TryReadInt32LittleEndian(data, out x);
                    }
                    return {{access}};
                }
                """));
            Assert.Contains(result.Diagnostics, d => d.Code == "ZPH2001");
        }
    }

    [Fact]
    public void CheckedEntryAndNativeBindingGuardReadTheSameField()
    {
        const string Body = """
            [CheckedEntryPoint, Pure, NoAlloc, Total]
            private static verified ushort Version(ReadOnlySpan<byte> src)
                requires src.Length >= 4 && ReadUInt16BigEndian(src) == 42;
                ensures result == ReadUInt16LittleEndian(src[2..]);
                => ReadUInt16LittleEndian(src[2..]);
            """;
        VerificationResult result = Verify(Body, new() { NativeTarget = NativeTarget.LinuxX64, NativeLibraryName = "fields" });
        Assert.NotNull(result.Methods.Single().GuardSha256);
        Assert.Contains("BinaryPrimitives.ReadUInt16BigEndian", result.NativeObject!.ManagedBindings);
    }

    [Fact]
    public void RequiresTheExactFrameworkMethodAndSignature()
    {
        Fail("ZPH1006", """
            static class BinaryPrimitives { public static int ReadInt32BigEndian(ReadOnlySpan<byte> s) => 0; }
            static verified int Read(ReadOnlySpan<byte> s) requires s.Length >= 4; => BinaryPrimitives.ReadInt32BigEndian(s);
            """, dialect: true);
        var source = new CilType(SignatureTypeCode.Byte, CilKind.ReadOnlySpan);
        var result = new CilType(SignatureTypeCode.Int32);
        Assert.NotNull(BinaryPrimitive.Resolve("ReadInt32BigEndian", result, source, null));
        Assert.Null(BinaryPrimitive.Resolve("ReadInt32BigEndian", result, source with { Kind = CilKind.Span }, null));
        Assert.Null(BinaryPrimitive.Resolve("ReadInt32BigEndian", result with { EnumName = "Mode" }, source, null));
        Assert.Null(BinaryPrimitive.Resolve("ReadUInt32BigEndian", result, source, null));
        Assert.Null(BinaryPrimitive.Resolve("ReadInt32BigEndian", result, source, result));
        Assert.Null(BinaryPrimitive.Resolve("TryReadInt32BigEndian", new(SignatureTypeCode.Boolean), source, result));
        Assert.Null(BinaryPrimitive.Resolve("ReverseEndianness", new(SignatureTypeCode.Char), new(SignatureTypeCode.Char), null));
    }

    [Theory]
    [InlineData("static verified int Get(ReadOnlySpan<byte> src) requires src.Length >= 4; => ReadInt32BigEndian(src);")]
    [InlineData("static verified bool Put(Span<byte> dst, ulong v) modifies dst; => TryWriteUInt64BigEndian(dst, v);")]
    [InlineData("static verified int Try(ReadOnlySpan<byte> src) { TryReadInt32BigEndian(src, out int n); return n; }")]
    public void RefusesAStaleAssemblyThatSwapsByteOrder(string body)
    {
        using var stream = new MemoryStream();
        Assert.True(Compile(body.Replace("BigEndian", "LittleEndian")).Compilation.Emit(stream).Success);
        var result = new ZephyrVerifier().VerifyImage(Compile(body), ImmutableArray.Create(stream.ToArray()));
        Assert.Empty(result.VerifiedImage);
        Assert.Contains(result.Diagnostics, error => error.Code == "ZPH4002");
    }
}
