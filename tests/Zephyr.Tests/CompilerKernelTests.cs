using System;
using System.Buffers.Binary;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class CompilerKernelTests
{
    [Fact]
    public void BinarySearchChoosesTheFirstOccurrenceOrTheEndSentinel()
    {
        int[] offsets = [0, 0, 1, 4, 4, 4, 17, 19, 19, 20];
        for (int source = -1; source <= 21; source++)
        {
            int first = Array.FindIndex(offsets, offset => offset >= source);
            Assert.Equal(first == -1 ? offsets.Length - 1 : first, SourceMap.LowerBound(offsets, source));
        }

        Assert.Equal(0, SourceMap.LowerBound([0], int.MaxValue));
        Assert.Equal(0, SourceMap.LowerBound([0], int.MinValue));
    }

    [Fact]
    public void EmittedArm64BranchFieldsSurviveIndependentDecoding()
    {
        int[] limits = [1 << 18, 1 << 25];
        foreach (int limit in limits)
        {
            foreach (int delta in new[] { int.MinValue, -limit - 1, -limit, -1, 0, 1, limit - 1, limit, int.MaxValue })
            {
                bool valid = delta != 0 && delta >= -limit && delta < limit;
                bool conditional = limit == 1 << 18;
                for (uint condition = 0; condition < 16; condition++)
                {
                    uint encoded = conditional
                        ? BranchEncoding.Arm64Conditional(delta, condition)
                        : BranchEncoding.Arm64Jump(delta);
                    if (!valid || conditional && condition is not (<= 3 or >= 8 and <= 13))
                    {
                        Assert.Equal(0u, encoded);
                        continue;
                    }

                    Arm64Instruction instruction = Arm64Instruction.Decode(encoded, limit, 2 * limit, allowLoop: true);
                    Assert.Equal(delta, instruction.Displacement);
                    Assert.Equal(conditional ? Arm64Operation.BranchConditional : Arm64Operation.Branch, instruction.Operation);
                    if (conditional)
                    {
                        Assert.Equal((int)condition, instruction.Test);
                    }
                }
            }
        }
    }

    [Fact]
    public void EveryEmittedArm64WordIsLittleEndian()
    {
        uint[] words = [0, 0x80010203, 0x14000001, 0xD65F03C0, uint.MaxValue];
        byte[] bytes = new byte[words.Length * sizeof(uint)];
        InstructionWriter.WriteArm64([], []);
        InstructionWriter.WriteArm64(words, bytes);
        Assert.Equal(Convert.FromHexString("000000000302018001000014C0035FD6FFFFFFFF"), bytes);
        for (int i = 0; i < words.Length; i++)
        {
            Assert.Equal((words[i], (i + 1) * 4), OperandReader.Read32(bytes, i * 4));
        }
    }

    [Fact]
    public void EmbeddedLiteralsKeepEveryBitAtItsLittleEndianPosition()
    {
        Span<byte> bytes = stackalloc byte[8];
        foreach (int size in new[] { 1, 2, 4, 8 })
        {
            for (int bit = 0; bit < size * 8; bit++)
            {
                bytes.Fill(0xFF);
                bytes[..size].Clear();
                bytes[bit / 8] = (byte)(1 << (bit % 8));
                Assert.Equal(1UL << bit, OperandReader.ReadElement(bytes[..size]));
            }
        }
    }

    [Fact]
    public void ComparisonBlocksCoverOnlyTheRequestedRange()
    {
        foreach (int maximum in new[] { 1, 2, 4, 8 })
        {
            for (int remaining = 1; remaining <= 257; remaining++)
            {
                foreach (int length in new[] { remaining, 1024, int.MaxValue })
                {
                    int offset = length - remaining;
                    while (offset < length)
                    {
                        (int size, int next) = TableEncoding.NextBlock(length, offset, maximum);
                        int expected = maximum;
                        while (expected > length - offset)
                        {
                            expected /= 2;
                        }

                        Assert.Equal(expected, size);
                        Assert.Equal(checked(offset + size), next);
                        offset = next;
                    }
                }
            }
        }
    }

    [Fact]
    public void PackedTablesTruncateAtEveryByteAndZeroPadTheRemainingLanes()
    {
        Span<byte> bytes = stackalloc byte[10];
        for (int length = 1; length <= 8; length++)
        {
            bytes.Fill(0xFF);
            Span<byte> slice = bytes.Slice(1, length);
            Assert.Equal(ulong.MaxValue >> ((8 - length) * 8), TableEncoding.Pack(slice));
            for (int bit = 0; bit < length * 8; bit++)
            {
                slice.Clear();
                slice[bit / 8] = (byte)(1 << (bit % 8));
                Assert.Equal(1UL << bit, TableEncoding.Pack(slice));
            }
        }
    }

    [Fact]
    public void OperandReadersAdvanceExactlyOnceOrRejectTheEntireField()
    {
        byte[] data = Convert.FromHexString("00112233445566778899AABBCCDDEEFF");
        foreach (int position in new[] { int.MinValue, -1, 0, 1, 4, 7, 8, 9, 11, 12, 13, 16, 17, int.MaxValue })
        {
            (uint, int) word = position < 0 || position > data.Length - 4
                ? (0, -1) : (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(position)), position + 4);
            (ulong, int) pair = position < 0 || position > data.Length - 8
                ? (0, -1) : (BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(position)), position + 8);
            Assert.Equal(word, OperandReader.Read32(data, position));
            Assert.Equal(pair, OperandReader.Read64(data, position));
        }
    }

    [Fact]
    public void X64BranchPatchOnlyChangesItsOwnFourBytes()
    {
        byte[] code = new byte[300];
        foreach (int site in new[] { 0, 1, 128, code.Length - 4 })
        {
            foreach (int target in new[] { 0, 2, 128, code.Length - 1 })
            {
                Array.Fill(code, (byte)0xCC);
                BranchEncoding.PatchX64(code, site, target);
                int displacement = BinaryPrimitives.ReadInt32LittleEndian(code.AsSpan(site));
                Assert.Equal(target, DecoderRules.RelativeTarget(site + 4, displacement, code.Length));
                Assert.True(code.AsSpan(0, site).IndexOfAnyExcept((byte)0xCC) < 0);
                Assert.True(code.AsSpan(site + 4).IndexOfAnyExcept((byte)0xCC) < 0);
            }
        }
    }

    [Fact]
    public void X64StackSlotsAgreeWithTheIndependentAccessCheck()
    {
        for (int slot = 16; slot <= 33; slot++)
        {
            int displacement = RegisterRules.X64Displacement(slot);
            Assert.Equal(slot, RegisterRules.X64Slot(displacement));
            Assert.Equal(slot, RegisterAnalysis.X64Slot(displacement));
            Assert.True(DecoderRules.IsStackAccess(displacement, store: false));
            Assert.Equal(slot < 32, DecoderRules.IsStackAccess(displacement, store: true));
        }

        foreach (int offset in new[] { int.MinValue, -136, -1, 0, 24, int.MaxValue })
        {
            Assert.False(DecoderRules.IsStackAccess(offset, store: false));
            Assert.False(DecoderRules.IsStackAccess(offset, store: true));
        }
    }

    [Fact]
    public void LoopAnalysisUsesTheOldValueBeforeWritingTheSameSlot()
    {
        for (int source = 0; source < 34; source++)
        {
            for (int destination = -1; destination < 34; destination++)
            {
                ulong input = 1UL << source;
                ulong output = destination == -1 ? 0 : 1UL << destination;
                var first = RegisterAnalysis.Observe(0, 0, input, destination);
                Assert.Equal((input, output), first);
                // A later read of the value just defined does not depend
                // on the register contents at the start of the iteration.
                var second = RegisterAnalysis.Observe(first.Inputs, first.Writes, output, source);
                Assert.Equal((input, output | input), second);
            }
        }
    }

    [Fact]
    public void MalformedBranchAndSwitchOperandsNeverWrapIntoTheBody()
    {
        const int End = int.MaxValue;
        Assert.Equal(0, DecoderRules.RelativeTarget(End, -End, End));
        Assert.Equal(End - 1, DecoderRules.RelativeTarget(End, -1, End));
        Assert.Equal(-1, DecoderRules.RelativeTarget(End, 0, End));
        Assert.Equal(-1, DecoderRules.RelativeTarget(End, int.MaxValue, End));
        Assert.Equal(-1, DecoderRules.RelativeTarget(End, int.MinValue, End));
        Assert.Equal(End, DecoderRules.SwitchEnd(End - 4, 1, End));
        Assert.Equal(-1, DecoderRules.SwitchEnd(End - 3, 1, End));
        Assert.Equal(-1, DecoderRules.SwitchEnd(3, int.MaxValue, End));
        Assert.Equal(-1, DecoderRules.SwitchEnd(3, int.MinValue, End));
    }
}
