using System;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NativeTableTests() : NativeVerificationTest(NativeTarget.LinuxArm64)
{
    private const string Pick = """
        [Total, Pure, NoAlloc]
        static verified byte Pick(int index)
            requires index >= 0 && index < 3;
        {
            ReadOnlySpan<byte> table = [0x31, 0x5A, 0xBA];
            return table[index];
        }
        """;

    [Theory]
    [InlineData("byte", "0, 10, 100, 0x85, 0xA5, 0xE0, 0x7E, 0x5A, 255, 0x7F, 1, 2, 3, 4, 5, 6, 7, 8, 9")]
    [InlineData("sbyte", "-1, -120, 1, 55, 100, -1, -80, 5, -128")]
    [InlineData("short", "-7, 0, 100, 1, short.MinValue, short.MaxValue, 4")]
    [InlineData("ushort", "0x8000, 65535, 1, 0, 0xA527")]
    [InlineData("int", "int.MaxValue, int.MinValue, -1, 0, -12, 1, 100")]
    [InlineData("uint", "1, uint.MaxValue, 0x70, 0x80000001")]
    [InlineData("long", "long.MinValue, long.MaxValue, -1, 0, 27")]
    [InlineData("ulong", "ulong.MaxValue, 0, 0xFEDCBA9876543210UL, 0x8000000000000001UL")]
    [InlineData("char", "'a', '\\uFFFF', 'Ω', 'Q', '5'")]
    public void ReadsAcrossPackedWordBoundaries(string type, string elements)
    {
        string source = $$"""
            [Total, Pure, NoAlloc]
            static verified {{type}} Read(int index)
                requires index >= 0 && index < {{elements.Split(',').Length}};
            {
                ReadOnlySpan<{{type}}> table = [{{elements}}];
                return table[index];
            }
            """;
        foreach (NativeTarget target in new[] { NativeTarget.LinuxArm64, NativeTarget.LinuxX64 })
        {
            Assert.NotEmpty(Body(source, target));
        }
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void PreservesTablesThroughCallsSlicesAndLoopCaptures(NativeTarget target)
    {
        const string Source = """
            public enum Priority : byte { Default, Block, Ask, Permit }

            [Total, Pure, NoAlloc]
            static verified Priority Last(ReadOnlySpan<Priority> view)
                requires view.Length > 0;
                ensures result == view[view.Length - 1];
                => view[^1];

            [Total, Pure, NoAlloc]
            static verified Priority End()
                ensures result == Priority.Ask;
                => Last([Priority.Block, Priority.Permit, Priority.Ask]);

            [Total, Pure, NoAlloc]
            static verified int Slice(int n)
                requires n >= 0 && n < 4;
                ensures result == n + 1;
            {
                ReadOnlySpan<int> table = [100, 1, 2, 3, 4, 200];
                ReadOnlySpan<int> selected = table[1..^1];
                return selected[n];
            }

            [Total, Pure, NoAlloc]
            static verified int Find(byte needle)
            {
                ReadOnlySpan<byte> table = [8, 5, 4];
                int count = 0;
                foreach (byte n in table)
                {
                    invariant count >= 0 && count <= 3;
                    if (n == needle) return count;
                    if (count < 3) count++;
                }
                return -1;
            }
            """;
        Pass(Source, true, new() { NativeTarget = target });
    }

    [Fact]
    public void Arm64RejectsAChangedPackedElementWithoutAPostcondition()
    {
        byte[] body = Body(Pick, NativeTarget.LinuxArm64);
        ImmutableArray<uint> words = [.. Enumerable.Range(0, body.Length / 4).Select(i =>
            BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(i * 4)))];
        int offset = Array.FindIndex(Arm64Instruction.DecodeBody(words.AsSpan(), allowLoop: false), op =>
            op.Operation == Arm64Operation.MoveZero && op.Immediate == 0x5A31);
        Assert.True(offset >= 0);
        WithVerifiedSource("using System; using Zephyr; class Subject { " + Pick + " }", verifier =>
        {
            verifier.VerifyArm64(words);
            var error = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyArm64(words.SetItem(offset, words[offset] ^ (1u << 5))));
            Assert.Equal("ZPH5002", error.Code);
        });
    }

    [Fact]
    public void X64RejectsAChangedPackedElementWithoutAPostcondition()
    {
        byte[] body = Body(Pick, NativeTarget.LinuxX64);
        int offset = body.AsSpan().IndexOf(new byte[] { 0x31, 0x5A, 0xBA, 0 });
        Assert.True(offset >= 0);
        WithVerifiedSource("using System; using Zephyr; class Subject { " + Pick + " }", verifier =>
        {
            verifier.VerifyX64([.. body]);
            body[offset + 1] ^= 1;
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64([.. body]));
            Assert.Equal("ZPH5002", error.Code);
        });
    }

    private static byte[] Body(string method, NativeTarget target)
    {
        VerificationResult result = Pass(method, true, new() { NativeTarget = target });
        NativeSymbol symbol = Assert.Single(result.NativeObject!.Symbols);
        return result.NativeObject.Image.AsSpan(symbol.Offset, symbol.Size).ToArray();
    }
}
