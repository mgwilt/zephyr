using System;
using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NativeStackBufferTests() : NativeVerificationTest(NativeTarget.LinuxArm64)
{
    private const string ReverseFill = """
        [Total, Pure, NoAlloc]
        static verified int Pick(int index, int value)
            requires index >= 0 && index < 4;
            ensures result == value;
        {
            Span<int> data = stackalloc int[4];
            for (int i = data.Length - 1; i >= 0; --i)
                data[i] = value;
            return data[index];
        }
        """;

    [Theory]
    [InlineData("sbyte", "-128, -1, 0, 127")]
    [InlineData("byte", "9, 9, 9, 9")]
    [InlineData("short", "short.MinValue, -123, 0, short.MaxValue")]
    [InlineData("ushort", "0xF123, 0xA000, 0, 1")]
    [InlineData("char", "'Ω', 'a', '2', '!'")]
    [InlineData("int", "int.MinValue, -1, 0, int.MaxValue")]
    [InlineData("uint", "uint.MaxValue, 0x80000000, 2, 3")]
    [InlineData("long", "long.MinValue, -13, 0, long.MaxValue")]
    [InlineData("ulong", "0, 0xABCDEF0123456789UL, 2, ulong.MaxValue")]
    public void ExtendsOnlyTheSelectedElement(string type, string contents)
    {
        string source = $$"""
            [Total, Pure, NoAlloc]
            static verified {{type}} Read(int at, int change, {{type}} replacement)
                requires at >= 0 && at < 4 && change >= 0 && change < 4;
                ensures at != change || result == replacement;
            {
                Span<{{type}}> items = stackalloc {{type}}[] { {{contents}} };
                ReadOnlySpan<{{type}}> view = items;
                items[change] = replacement;
                return view[at];
            }
            """;
        Assert.NotEmpty(EmitBody(source, NativeTarget.LinuxArm64));
        Assert.NotEmpty(EmitBody(source, NativeTarget.LinuxX64));
    }

    [Theory]
    [InlineData(NativeTarget.MacOSArm64)]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void ChecksInitializedCellsAcrossLoopEdges(NativeTarget target)
    {
        Pass(ReverseFill, true, new() { NativeTarget = target });
        Pass("""
            [Total, Pure, NoAlloc]
            static verified int Select(int at, int first, int last)
                requires at >= 0 && at < 4;
                ensures result == (at == 0 ? first : at == 1 ? -1 : at == 2 ? 2 : last);
            {
                Span<int> values = stackalloc int[] { first, -1, 2, last };
                Span<int> scratch = stackalloc int[5];
                Span<int> target = scratch[1..];
                for (int i = 0; i < values.Length; i++)
                    target[i] = values[i];
                return scratch[at + 1];
            }
            """, true, new() { NativeTarget = target });
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void SpansMultipleWordsAndChecksAPartialLastWord(NativeTarget target)
    {
        Pass("""
            [Total, Pure, NoAlloc]
            static verified int Wide(int index)
                requires index >= 0 && index < 16;
                ensures result == 42;
            {
                Span<int> data = stackalloc int[16];
                for (int i = 15; i >= 0; --i)
                    data[i] = 42;
                return data[index];
            }

            [Total, Pure, NoAlloc]
            static verified int Narrow(int index, sbyte value)
                requires index >= 0 && index < 9;
                ensures result == (index == 8 ? -128 : value);
            {
                Span<sbyte> data = stackalloc sbyte[9];
                data.Fill(value);
                data[^1] = -128;
                return data[index];
            }
            """, true, new() { NativeTarget = target });
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void PreservesCallerStorageAndAliasesOnBothSidesOfAnInlinedCall(NativeTarget target)
    {
        Pass("""
            [Total, NoAlloc]
            static verified void Change(Span<int> data, int value)
                requires data.Length >= 1;
                modifies data[..1];
                ensures data[0] == value;
            {
                if (value < 0)
                {
                    data[0] = value;
                    return;
                }
                data[0] = Math.Max(value, 0);
            }

            [Total, NoAlloc]
            static verified int Stage(Span<int> output, int i, int value)
                requires i >= 0 && i < 4 && output.Length >= 4;
                modifies output[..4];
                ensures result == value && output[i] == value;
            {
                Span<int> values = stackalloc int[] { 10, 20, 30, 40 };
                ReadOnlySpan<int> original = values;
                Change(values[i..], value);
                values.CopyTo(output);
                return original[i];
            }
            """, true, new() { NativeTarget = target });
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void CopiesBothDirectionsAcrossDynamicallySizedViews(NativeTarget target)
    {
        Pass("""
            [Total, Pure, NoAlloc]
            static verified int Stage(ReadOnlySpan<int> input, int count)
                requires input.Length >= 3 && count >= 0 && count <= 3;
                ensures result == (count == 0 ? 10 : input[count - 1]);
            {
                Span<int> data = stackalloc int[] { 10, 20, 30, 40 };
                input[..count].CopyTo(data[1..]);
                return data[count];
            }

            [Total, Pure, NoAlloc]
            static verified int Shift(int count, int a, int b)
                requires count >= 0 && count <= 3;
                ensures result == (count < 2 ? a : count == 2 ? b : 3);
            {
                Span<int> data = stackalloc int[] { a, b, 3, 4 };
                data[..count].CopyTo(data[1..]);
                return data[count];
            }

            [Total, Pure, NoAlloc]
            static verified int Compact(int cut)
                requires cut >= 0 && cut <= 4;
                ensures result == (cut < 2 || cut == 4 ? 1 : cut + 1);
            {
                Span<int> data = stackalloc int[] { 1, 2, 3, 4 };
                bool copied = data[cut..].TryCopyTo(data[..cut]);
                return data[0];
            }
            """, true, new() { NativeTarget = target });
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void SearchesAndComparesTheSelectedWindow(NativeTarget target)
    {
        Pass("""
            [Total, Pure, NoAlloc]
            static verified bool Marker(int start)
                requires start >= 0 && start <= 4;
                ensures result == (start == 1);
            {
                Span<byte> data = stackalloc byte[4];
                data.Clear();
                ReadOnlySpan<byte> mark = "abc"u8;
                mark.CopyTo(data[1..]);
                return data[start..].SequenceEqual(mark);
            }

            [Total, Pure, NoAlloc]
            static verified int Last(int n)
                requires n >= 0 && n <= 4;
                ensures result == (n < 2 ? -1 : n - 1);
            {
                Span<short> codes = stackalloc short[] { 3, -1, -7, -2 };
                return codes[..n].LastIndexOfAnyInRange((short)-7, (short)-1);
            }

            [Total, Pure, NoAlloc]
            static verified int Except(int n)
                requires n >= 0 && n <= 4;
                ensures result == (n == 4 ? -1 : 3 - n);
            {
                Span<int> codes = stackalloc int[4];
                codes.Fill(2);
                codes[3] = 5;
                return codes[n..].IndexOfAnyExcept(1, 2, 3);
            }
            """, true, new() { NativeTarget = target });
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void WritesAndReadsFieldsInBothByteOrdersOrLeavesBytesAlone(NativeTarget target)
    {
        const string Methods = """
            [Total, Pure, NoAlloc]
            static verified long Read(int start, long a)
                requires start >= 0 && start <= 8;
                ensures result == (start == 0 ? Binary.ReverseEndianness(a) : 0L);
            {
                Span<byte> data = stackalloc byte[8];
                Binary.WriteInt64BigEndian(data, a);
                bool ok = Binary.TryReadInt64LittleEndian(data[start..], out long value);
                return value;
            }

            [Total, Pure, NoAlloc]
            static verified int Write(int start, int a)
                requires start >= 0 && start <= 4;
                ensures result == (start == 0 ? a : 0);
            {
                Span<byte> data = stackalloc byte[4];
                data.Clear();
                bool ok = Binary.TryWriteInt32LittleEndian(data[start..], a);
                return Binary.ReadInt32LittleEndian(data);
            }
            """;
        Pass(Methods.Replace("Binary.", "System.Buffers.Binary.BinaryPrimitives.", StringComparison.Ordinal),
            true, new() { NativeTarget = target });
    }

    [Theory]
    [InlineData("Span<byte> data = stackalloc byte[n]; return data.Length;", "ZPH5001")]
    [InlineData("Span<byte> data = stackalloc byte[137]; return data.Length;", "ZPH5001")]
    [InlineData("Span<byte> data = stackalloc byte[4]; data[0] = 5; return data[n];", "ZPH2015")]
    [InlineData("Span<byte> data = stackalloc byte[4]; data[..2].Clear(); return data[3];", "ZPH2015")]
    [InlineData("Span<byte> data = stackalloc byte[4]; data.Clear(); return data[n + 1];", "ZPH2005")]
    public void FailsClosedWithoutEmittingAnObject(string body, string code)
    {
        string source = "[Total, NoAlloc] static verified int Read(int n) requires n >= 1 && n < 4; { " + body + " }";
        VerificationResult result = Check(source, true, new() { NativeTarget = NativeTarget.LinuxArm64 });
        Assert.Null(result.NativeObject);
        Assert.Equal(code, Assert.Single(result.Diagnostics).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsAChangedStoreAtTheLoopCutEvenWhenTheResultIsConstant(bool x64)
    {
        string source = ReverseFill.Replace("ensures result == value;", "", StringComparison.Ordinal)
            .Replace("return data[index];", "return 0;", StringComparison.Ordinal);
        RejectChangedSelect(source, x64);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsReadingTheWrongWordAfterAConstantInitializer(bool x64)
    {
        // No postcondition hints at the expected value. The decoded
        // return still has to match C# for every permitted index.
        RejectChangedSelect("""
            [Total, Pure, NoAlloc]
            static verified int Lookup(int index)
                requires index >= 0 && index < 4;
            {
                Span<int> data = stackalloc int[] { -1, 2, -3, 4 };
                return data[index];
            }
            """, x64);
    }

    private void RejectChangedSelect(string source, bool x64)
    {
        string code = "using System; using Zephyr; class C { " + source + " }";
        if (x64)
        {
            byte[] bytes = EmitBody(source, NativeTarget.LinuxX64);
            var select = X64Instruction.Decode(bytes, allowLoop: true).First(i => i.Operation == X64Operation.Select);
            int opcode = select.Offset + (select.Width == 64 ? 1 : 0);
            Assert.Equal(0x0F, bytes[opcode]);
            WithVerifiedSource(code, verifier =>
            {
                verifier.VerifyX64([.. bytes]);
                bytes[opcode + 1] ^= 1;
                var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64([.. bytes]));
                Assert.Equal("ZPH5002", error.Code);
            });
        }
        else
        {
            var words = Arm64Words(source);
            var body = Arm64Instruction.DecodeBody(words.AsSpan(), allowLoop: true);
            int select = Array.FindIndex(body, instruction => instruction.Operation == Arm64Operation.Select);
            Assert.True(select >= 0);
            WithVerifiedSource(code, verifier =>
            {
                verifier.VerifyArm64(words);
                var error = Assert.Throws<VerificationFailure>(() =>
                    verifier.VerifyArm64(words.SetItem(select, words[select] ^ (1u << 12))));
                Assert.Equal("ZPH5002", error.Code);
            });
        }
    }
}
