using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class Utf8LiteralTests : VerificationTest
{
    private const string Text = """"
        [Total, Pure, NoAlloc]
        static verified byte Lookup(int index)
            requires index >= 0 && index < 9;
            ensures index != 0 || result == 65;
            ensures index != 1 && index != 8 || result == 0;
            ensures index != 2 || result == 0xC3;
            ensures index != 3 || result == 0xA9;
            ensures index != 4 || result == 0xF0;
            ensures index != 5 || result == 0x9F;
            ensures index != 6 || result == 0x8C;
            ensures index != 7 || result == 0x8A;
        {
            ReadOnlySpan<byte> value = "A\0"u8 + ("é"u8 + "🌊\0"u8);
            return value[index];
        }

        [Total, Pure, NoAlloc]
        static verified int Empty() ensures result == 0; => ""u8.Length;

        [Total, Pure, NoAlloc]
        static verified bool Raw() ensures result;
        {
            ReadOnlySpan<byte> value = """\n"""u8;
            return value.Length == 2 && value[0] == 92 && value[1] == 110;
        }

        [Total, Pure, NoAlloc]
        static verified int SharedField() ensures result == 7;
        {
            ReadOnlySpan<byte> text = "RUN"u8;
            ReadOnlySpan<byte> bytes = [82, 85, 78, 0];
            return text.Length + bytes.Length;
        }
        """";

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void ValidatesTheLiteralAndExcludesExactlyOneCompilerTerminator(OptimizationLevel optimization)
    {
        var document = SourceDocument.Parse("Text.zcs", "using System; using Zephyr; class C { " + Text + " }");
        var input = ZephyrCompilation.Create([document], options: new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary, optimizationLevel: optimization, checkOverflow: true));
        VerificationResult result = new ZephyrVerifier().Verify(input, new() { CheckIntermediateLanguage = true });
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void TableIdentityIncludesTheLengthEvenWhenRoslynReusesTheField(NativeTarget target) =>
        Pass(Text, true, new() { NativeTarget = target });

    [Fact]
    public void RejectsReadingTheImplicitTerminator() =>
        Fail("ZPH2005", """
            static verified byte Read() => "é"u8[2];
            """, true);

    [Fact]
    public void JoinsUtf8LiteralsWithRuntimeDataInAnArray() =>
        Pass("""
            [Total]
            static verified int Write(byte id)
                ensures result == id + 10;
            {
                byte[] line = [.."RUN "u8, id, .."\n"u8];
                return line[4] + line[^1];
            }
            """, true, new() { CheckIntermediateLanguage = true });
}
