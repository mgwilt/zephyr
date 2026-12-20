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

    private const string Mark = """
        [Total, NoAlloc]
        static verified void Mark(Span<byte> destination)
            requires destination.Length >= 3;
            modifies destination;
        {
            ReadOnlySpan<byte> table = [0x31, 0x5A, 0xBA];
            table.CopyTo(destination);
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

    [Theory]
    [InlineData(Pick)]
    [InlineData(Mark)]
    public void Arm64RejectsAChangedPackedElementWithoutAPostcondition(string source)
    {
        byte[] body = Body(source, NativeTarget.LinuxArm64);
        ImmutableArray<uint> words = [.. Enumerable.Range(0, body.Length / 4).Select(i =>
            BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(i * 4)))];
        int offset = Array.FindIndex(Arm64Instruction.DecodeBody(words.AsSpan(), allowLoop: true), op =>
            op.Operation == Arm64Operation.MoveZero && op.Immediate == 0x5A31);
        Assert.True(offset >= 0);
        WithVerifiedSource("using System; using Zephyr; class Subject { " + source + " }", verifier =>
        {
            verifier.VerifyArm64(words);
            var error = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyArm64(words.SetItem(offset, words[offset] ^ (1u << 5))));
            Assert.Equal("ZPH5002", error.Code);
        });
    }

    [Theory]
    [InlineData(Pick)]
    [InlineData(Mark)]
    public void X64RejectsAChangedPackedElementWithoutAPostcondition(string source)
    {
        byte[] body = Body(source, NativeTarget.LinuxX64);
        // A spill can contain an earlier copy of the same immediate. Mutate
        // the final load feeding the shift, including in a counted copy.
        int offset = body.AsSpan().LastIndexOf(new byte[] { 0x31, 0x5A, 0xBA, 0 });
        Assert.True(offset >= 0);
        WithVerifiedSource("using System; using Zephyr; class Subject { " + source + " }", verifier =>
        {
            verifier.VerifyX64([.. body]);
            body[offset + 1] ^= 1;
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64([.. body]));
            Assert.Equal("ZPH5002", error.Code);
        });
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void ChecksBothSourceAndDestinationSlicesForTableCopies(NativeTarget target) =>
        Pass("""
            [Total, NoAlloc]
            static verified bool TryRange(Span<short> destination, int offset, int count)
                requires offset >= 0 && offset <= 5 && count >= 0 && count <= 5 - offset;
                requires destination.Length > 0;
                modifies destination[1..];
                ensures result == (destination.Length > count);
                ensures result || UnchangedFrom(destination, 0);
                ensures !result || UnchangedFrom(destination, count + 1);
            {
                ReadOnlySpan<short> mark = [-1, 0x0013, 0x0123, short.MaxValue, short.MinValue];
                return mark.Slice(offset, count).TryCopyTo(destination[1..]);
            }

            [Total, NoAlloc]
            static verified void Header(Span<byte> destination)
                requires destination.Length >= 7;
                modifies destination[..7];
                ensures destination[0] == 82 && destination[6] == 10;
                ensures UnchangedFrom(destination, 7);
            {
                "REVIEW\n"u8.CopyTo(destination);
            }

            [Total, NoAlloc]
            static verified bool Empty(Span<byte> destination)
                modifies destination;
                ensures result && UnchangedFrom(destination, 0);
                => ""u8.TryCopyTo(destination);
            """, true, new() { NativeTarget = target });

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void ReadsFieldsAcrossWordBoundariesAndZerosShortReads(NativeTarget target) =>
        Pass("""
            [Total, NoAlloc, Pure]
            static verified int Fixed()
                ensures result == unchecked((int)0xFFACCBEE);
            {
                ReadOnlySpan<byte> header = [0xFF, 0xAC, 0xCB, 0xEE, 4];
                return System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header);
            }

            [Total, NoAlloc, Pure]
            static verified long Truncated()
                ensures result == 0;
            {
                if (System.Buffers.Binary.BinaryPrimitives.TryReadInt64LittleEndian("abc"u8, out long value))
                    return 1;
                return value;
            }

            [Total, NoAlloc, Pure]
            static verified uint Status(int position)
                requires position >= 0 && position <= 9;
                ensures position <= 5 || result == 0;
                ensures position != 1 || result == 0xEECBACFFU;
            {
                ReadOnlySpan<byte> header = [0x20, 0xFF, 0xAC, 0xCB, 0xEE, 4, 5, 6, 7];
                System.Buffers.Binary.BinaryPrimitives.TryReadUInt32LittleEndian(header[position..], out uint code);
                return code;
            }

            [Total, NoAlloc, Pure]
            static verified long Big(int position)
                requires position >= 0 && position < 3;
            {
                ReadOnlySpan<byte> header = [0x20, 0xFF, 0xAC, 0xCB, 0xEE, 4, 5, 6, 7, 9];
                return System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(header.Slice(position, 8));
            }
            """, true, new() { NativeTarget = target });

    private static byte[] Body(string method, NativeTarget target)
    {
        VerificationResult result = Pass(method, true, new() { NativeTarget = target });
        NativeSymbol symbol = Assert.Single(result.NativeObject!.Symbols);
        return result.NativeObject.Image.AsSpan(symbol.Offset, symbol.Size).ToArray();
    }
}
