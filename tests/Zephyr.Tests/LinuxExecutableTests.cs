using System;
using System.IO;
using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class LinuxExecutableTests : VerificationTest
{
    private static readonly VerificationOptions s_command = new()
    {
        NativeTarget = NativeTarget.LinuxX64,
        NativeExecutable = true
    };

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void ValidatesEveryHeaderStartupAndKernelByte(NativeTarget target)
    {
        VerificationResult result = Pass("""
            [Total] static verified byte Main(ReadOnlySpan<byte> input)
                ensures result == (input.Length == 0 ? 0 : input[0]);
                => input.Length == 0 ? (byte)0 : input[0];
            """, dialect: true, s_command with { NativeTarget = target });
        NativeObjectFile file = result.NativeObject!;
        NativeSymbol symbol = Assert.Single(file.Symbols);
        NativeEntryPoint entry = Assert.IsType<NativeEntryPoint>(file.EntryPoint);
        Assert.Equal(entry.Symbol, symbol.Name);
        Assert.Equal(entry.Offset + entry.Size, symbol.Offset);
        Assert.Equal(symbol.Offset + symbol.Size, file.Image.Length);
        Assert.Null(file.ManagedBindings);
        Assert.Empty(file.Header);
        Assert.Contains(result.Methods.Single().Obligations, o => o.Layer == "linux-entry" && o.Kind == "ZPH5007");

        byte[] image = file.Image.ToArray();
        byte[] kernel = file.Image.AsSpan(symbol.Offset, symbol.Size).ToArray();
        LinuxImage.Validate(image, target, kernel);
        for (int i = 0; i < image.Length; i++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                image[i] ^= (byte)(1 << bit);
                Assert.Throws<InvalidDataException>(() => LinuxImage.Validate(image, target, kernel));
                image[i] ^= (byte)(1 << bit);
            }
        }

        Assert.Throws<InvalidDataException>(() => LinuxImage.Validate(image.AsSpan(0, 175), target, kernel));
        Assert.Throws<InvalidDataException>(() => LinuxImage.Validate(image.AsSpan(0, image.Length - 1), target, kernel));
        Assert.Throws<InvalidDataException>(() => LinuxImage.Validate([.. image, 0], target, kernel));
    }

    [Theory]
    [InlineData("static verified byte Main(ReadOnlySpan<byte> x) => 0;")]
    [InlineData("[Total] static verified int Main(ReadOnlySpan<byte> x) => 0;")]
    [InlineData("[Total] static verified byte Main(Span<byte> x) => 0;")]
    [InlineData("[Total] static verified byte Main(ReadOnlySpan<int> x) => 0;")]
    [InlineData("[Total] static verified byte Entry(ReadOnlySpan<byte> x) => 0;")]
    [InlineData("[Total] static verified byte Main(ReadOnlySpan<byte> x) requires x.Length > 0; => x[0];")]
    [InlineData("[Total] static verified byte Main(ReadOnlySpan<byte> x) => 0; static verified byte F() => 1;")]
    [InlineData("static model byte Main(ReadOnlySpan<byte> x) => 0;")]
    public void RejectsAnEntryTheAdapterCannotCall(string method)
    {
        var result = Check(method, dialect: true, s_command);
        Assert.Contains(result.Diagnostics, d => d.Code == "ZPH5006");
        Assert.Null(result.NativeObject);
        Assert.Empty(result.VerifiedImage);
    }

    [Fact]
    public void RequiresAllMethodsAndRejectsOrdinaryHelpers()
    {
        var result = Check("""
            [Total] static verified byte Main(ReadOnlySpan<byte> x) => 0;
            static byte Other() => 1;
            """, dialect: true, s_command);
        Assert.Contains(result.Diagnostics, d => d.Code == "ZPH1001");
        Assert.Null(result.NativeObject);
    }

    [Fact]
    public void ExecutablesRequireLinuxWithoutLibraryBindings()
    {
        const string Method = "[Total] static verified byte Main(ReadOnlySpan<byte> x) => 0;";
        Assert.Throws<ArgumentException>(() => Check(Method, true, s_command with { NativeTarget = null }));
        Assert.Throws<ArgumentException>(() => Check(Method, true, s_command with { NativeTarget = NativeTarget.MacOSArm64 }));
        Assert.Throws<ArgumentException>(() => Check(Method, true, s_command with { NativeLibraryName = "policy" }));
    }
}
