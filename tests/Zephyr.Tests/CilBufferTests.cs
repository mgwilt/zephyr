using System.Collections.Immutable;
using System.IO;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class CilBufferTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    [Theory]
    [InlineData("byte")]
    [InlineData("sbyte")]
    [InlineData("short")]
    [InlineData("ushort")]
    [InlineData("char")]
    [InlineData("int")]
    [InlineData("uint")]
    [InlineData("long")]
    [InlineData("ulong")]
    public void PreservesWidthsForArrayAndSpanLoadsAndStores(string type)
    {
        Pass($$"""
            [Total, NoAlloc]
            static verified {{type}} Transfer({{type}}[] input, Span<{{type}}> output, int i)
                requires input != null && i >= 0 && i < input.Length && i < output.Length;
                modifies output;
                ensures output[i] == old(input[i]);
                ensures result == output[i];
            {
                output[i] = input[i];
                return output[i];
            }

            static verified {{type}} Return(ReadOnlySpan<{{type}}> input, {{type}}[] output)
                requires input.Length > 0 && output != null && output.Length > 0;
                modifies output;
                ensures output[0] == old(input[0]);
            {
                output[0] = input[0];
                return output[0];
            }
            """, dialect: true, options: s_il);
    }

    [Fact]
    public void HandlesNullAndIdentityTests()
    {
        Pass("""
            static verified int Length(int[]? data)
                ensures result == (data != null ? data.Length : 0);
                => data is null ? 0 : data.Length;
            static verified bool Same(int[]? a, int[]? b) => a == b;
            static verified bool Missing(int[]? a) => a == null;
            static verified bool Present(int[]? a) => a != null;
            static verified int EmptyLength() ensures result == 0; => Length(null);
            """, dialect: true, options: s_il);
    }

    [Theory]
    [InlineData("dst[0] = 2;", "ZPH4002")]
    [InlineData("dst[1] = 1;", "ZPH4002")]
    [InlineData("", "ZPH4002")]
    [InlineData("dst[dst.Length] = 1;", "ZPH2005")]
    public void RejectsChangedStoresWithIdenticalReturnValues(string body, string expected)
    {
        const string code = """
            static verified int Send(Span<byte> dst)
                requires dst.Length >= 2;
                modifies dst;
                ensures result == 1;
            {
                dst[0] = 1;
                return 1;
            }
            """;
        RejectImage(code, code.Replace("dst[0] = 1;", body), expected);
    }

    [Fact]
    public void RejectsChangedStoresAtTheInductionBoundary()
    {
        const string code = """
            static verified void Send(int[] dst)
                requires dst != null;
                modifies dst;
            {
                for (int i = 0; i < dst.Length; i++) dst[i] = i;
            }
            """;
        RejectImage(code, code.Replace("dst[i] = i;", "dst[i] = 0;"), "ZPH4002");
    }

    [Fact]
    public void CallResultsDependOnCurrentMemory()
    {
        Pass("""
            static verified int First(ReadOnlySpan<int> src)
                requires src.Length > 0;
                ensures result == src[0];
                => src[0];

            static verified bool Changed(Span<int> values)
                requires values.Length > 0 && values[0] != 0;
                modifies values;
                ensures result;
            {
                int previous = First(values);
                values[0] = 0;
                return previous != First(values);
            }
            """, dialect: true, options: s_il);
    }

    [Fact]
    public void DoesNotCoupleMutationsOfDifferentSlices()
    {
        const string code = """
            static verified void Set(Span<byte> dst)
                requires dst.Length > 0;
                modifies dst;
            {
                dst[0] = 42;
            }
            static verified void Write(Span<byte> bytes)
                requires bytes.Length >= 2;
                modifies bytes;
            {
                Set(bytes.Slice(0, 1));
            }
            """;
        RejectImage(code, code.Replace("Slice(0, 1)", "Slice(1, 1)"), "ZPH4002");
    }

    [Fact]
    public void RejectsBackwardsCopyInAnOtherwiseValidImage()
    {
        const string code = """
            static verified void Shift(Span<byte> data)
                requires data.Length == 4;
                modifies data;
            {
                data[..3].CopyTo(data[1..]);
            }
            """;
        RejectImage(code, code.Replace("data[..3].CopyTo(data[1..])", "data[1..].CopyTo(data[..3])"), "ZPH4002");
    }

    [Fact]
    public void DistinguishesFillFromClearWithTheSameWriteRegion()
    {
        const string code = "static verified void Mask(Span<byte> block) modifies block; => block.Fill(42);";
        RejectImage(code, code.Replace("Fill(42)", "Clear()"), "ZPH4002");
    }

    [Fact]
    public void AnArrayProofDoesNotGrantNativeCodeSupport()
    {
        const string code = "static verified int Size(byte[] data) requires data != null; => data.Length;";
        VerificationResult result = Check(code, dialect: true, s_il with { NativeTarget = NativeTarget.LinuxArm64 });
        Assert.Equal("ZPH5001", Assert.Single(result.Diagnostics).Code);
        Assert.Null(result.NativeObject);
    }

    private static void RejectImage(string original, string changed, string expected)
    {
        static ZephyrCompilation Compile(string methods) => ZephyrCompilation.Create([
            SourceDocument.Parse("Agent.zcs", "using System; static class Agent { " + methods + " }")
        ]);
        var verifier = new ZephyrVerifier();
        var source = Compile(original);
        Assert.True(verifier.Verify(source, s_il).Success);
        using var stream = new MemoryStream();
        Assert.True(Compile(changed).Compilation.Emit(stream).Success);
        var result = verifier.VerifyImage(source, ImmutableArray.Create(stream.ToArray()));
        Assert.False(result.Success);
        Assert.Empty(result.VerifiedImage);
        Assert.Contains(result.Diagnostics, error => error.Code == expected);
    }
}
