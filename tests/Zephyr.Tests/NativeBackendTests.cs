using System;
using System.Buffers.Binary;
using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NativeBackendTests : VerificationTest
{
    private static readonly NativeTarget[] s_targets = [NativeTarget.LinuxArm64, NativeTarget.LinuxX64];

    [Theory]
    [InlineData("int F(int a, int b) => a + b;")]
    [InlineData("int F() => -1;")]
    [InlineData("uint F(uint a, uint b) => (a - b) * b;")]
    [InlineData("long F(long a, long b) => (a & ~b) | (a ^ b);")]
    [InlineData("bool F(ulong a, ulong b) => a > b;")]
    [InlineData("bool F(long a, long b) => a <= b;")]
    [InlineData("bool F(bool value, bool other) => value && !other;")]
    [InlineData("int F(int n, int d) requires d > 0; => n / d;")]
    [InlineData("uint F(uint n) => n % 8;")]
    [InlineData("long F(long n, int bits) => (n >> bits) ^ (n << bits);")]
    [InlineData("ulong F(ulong n, int bits) => n >> bits;")]
    [InlineData("ulong F() => 0x9876543210ABCDEFUL;")]
    [InlineData("int F(int n) => n == 0 ? -1 : n + 725;")]
    [InlineData("short F(int n) => (short)n;")]
    [InlineData("ulong F(byte n) => n;")]
    [InlineData("long F(short n) => n;")]
    [InlineData("long F(int n) => (long)n;")]
    [InlineData("sbyte F(long n) => (sbyte)n;")]
    [InlineData("uint F(int n) => (uint)(n >>> 1);")]
    [InlineData("int F(int n) requires n > int.MinValue; => Math.Abs(n);")]
    [InlineData("int F(int n) => Math.Clamp(n, -100, 100);")]
    [InlineData("uint F(uint n, uint m) => Math.Min(m, n);")]
    [InlineData("int F(int n) => n switch { 1 => 2, 2 => 10, 3 => 0, 4 => 4, _ => -1 };")]
    [InlineData("void F() { }")]
    [InlineData("int F(int a, int b, int c, int d, int e, int f, int g, int h) => a + b + c + d + e + f + g + h;")]
    [InlineData("long F(long n, long d) requires d > 0; => n / d;")]
    [InlineData("ulong F(ulong n, ulong d) requires d > 0; => n / d;")]
    public void ProvesMachineResultsAgainstSource(string method)
    {
        foreach (NativeTarget target in s_targets)
        {
            Prove(method, target);
        }
    }

    private static void Prove(string method, NativeTarget target)
    {
        bool x64 = target == NativeTarget.LinuxX64;
        VerificationResult result = Pass("public static verified " + method, dialect: true, new() { NativeTarget = target });
        MethodVerification report = Assert.Single(result.Methods);
        Assert.Contains(report.Obligations, o => o.Layer == (x64 ? "x64" : "arm64"));
        Assert.NotNull(report.CilSha256);
        NativeSymbol symbol = Assert.Single(result.NativeObject!.Symbols);
        Assert.Equal(symbol.Sha256, x64 ? report.X64Sha256 : report.Arm64Sha256);
        Assert.Null(x64 ? report.Arm64Sha256 : report.X64Sha256);
        Assert.Equal("zephyr_Subject_F", symbol.Name);
        if (x64)
        {
            Assert.Equal(0xc3, result.NativeObject.Image[symbol.Offset + symbol.Size - 1]);
        }
        else
        {
            Assert.Equal(0xD65F03C0u, BinaryPrimitives.ReadUInt32LittleEndian(
                result.NativeObject.Image.AsSpan(symbol.Offset + symbol.Size - 4, 4)));
        }
    }

    [Theory]
    [InlineData(NativeTarget.MacOSArm64, 0xFEEDFACFu)]
    [InlineData(NativeTarget.LinuxArm64, 0x464C457Fu)]
    [InlineData(NativeTarget.LinuxX64, 0x464C457Fu)]
    public void ProducesDeterministicObjectsWithDistinctEntries(NativeTarget target, uint magic)
    {
        const string Code = """
            static verified int Second(int x) => x + 2;
            static verified int First(int x) => x + 1;
            """;
        NativeObjectFile Build() => Pass(Code, dialect: true, new() { NativeTarget = target }).NativeObject!;
        NativeObjectFile file = Build();
        Assert.Equal(magic, BinaryPrimitives.ReadUInt32LittleEndian(file.Image.AsSpan()));
        if (target != NativeTarget.MacOSArm64)
        {
            Assert.Equal(target == NativeTarget.LinuxX64 ? 62 : 183,
                BinaryPrimitives.ReadUInt16LittleEndian(file.Image.AsSpan(18, 2)));
        }

        Assert.True(file.Image.SequenceEqual(Build().Image));
        Assert.Equal(2, file.Symbols.Length);
        Assert.True(file.Symbols[0].Offset + file.Symbols[0].Size <= file.Symbols[1].Offset);
        Assert.Contains("int32_t zephyr_Subject_First(int32_t arg0);", file.Header);
    }

    [Theory]
    [InlineData("static verified int F(int n) => n; static verified int G(int n) => F(n);")]
    [InlineData("static verified int F(int n) => n; static verified long F(long n) => n;")]
    [InlineData("static verified int F(int a, int b, int c, int d, int e, int f, int g, int h, int i) => a;")]
    public void UnsupportedNativeProgramsNeverProduceAnObject(string code)
    {
        foreach (NativeTarget target in s_targets)
        {
            VerificationResult result = Check(code, dialect: true, new() { NativeTarget = target });
            Assert.Contains(result.Diagnostics, error => error.Code == "ZPH5001");
            Assert.Null(result.NativeObject);
            Assert.Empty(result.VerifiedImage);
        }
    }

    [Theory]
    [InlineData("byte", "uint8_t")]
    [InlineData("sbyte", "int8_t")]
    [InlineData("ushort", "uint16_t")]
    [InlineData("short", "int16_t")]
    [InlineData("char", "uint16_t")]
    [InlineData("int", "int32_t")]
    [InlineData("uint", "uint32_t")]
    [InlineData("long", "int64_t")]
    [InlineData("ulong", "uint64_t")]
    public void ChecksTypedLoadsAndStoresAndExposesTheCAbi(string element, string cType)
    {
        string method = $$"""
            static verified {{element}} Copy(ReadOnlySpan<{{element}}> src, Span<{{element}}> dst, int index)
                requires index >= 0 && index < src.Length && index < dst.Length;
                modifies dst;
                ensures result == old(src[index]);
                ensures dst[index] == result;
            {
                {{element}} value = src[index];
                dst[index] = value;
                return value;
            }
            """;
        foreach (NativeTarget target in s_targets)
        {
            VerificationResult result = Pass(method, dialect: true, new() { NativeTarget = target });
            Assert.Contains($"const {cType} *arg0, int32_t arg0_length, {cType} *arg1, int32_t arg1_length",
                    result.NativeObject!.Header);
        }
    }
}
