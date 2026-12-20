using System;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NativeReductionTests() : NativeVerificationTest(NativeTarget.LinuxArm64)
{
    internal const string Sum = """
        [Total] static verified long TotalCost(ReadOnlySpan<uint> data)
            ensures result == Sum(data);
        {
            long total = 0;
            foreach (uint item in data)
            {
                total = checked(total + item);
            }
            return total;
        }
        """;

    internal const string Count = """
        [Total] static verified int Count(ReadOnlySpan<byte> data)
            ensures result == CountOf(data, (byte)10);
        {
            int count = 0;
            foreach (byte item in data)
            {
                invariant count >= 0 && count <= iteration();
                invariant count == CountOf(data[..iteration()], (byte)10);
                if (item == 10)
                {
                    count++;
                }
            }
            return count;
        }
        """;

    internal static string Source(string method) =>
        "using System; using Zephyr; using static Zephyr.Contract; class C { " + method + " }";

    internal const string Search = """
        [Total] static verified int Find(ReadOnlySpan<byte> data, byte marker)
            ensures result == -1 || result >= 0 && result < data.Length && data[result] == marker;
            ensures ForAll(data[..(result == -1 ? data.Length : result)], item => item != marker);
        {
            for (int i = 0; i < data.Length; i++)
            {
                if (data[i] == marker)
                {
                    return i;
                }
            }
            return -1;
        }
        """;

    private static ImmutableArray<uint> Words(string method)
    {
        var result = Pass(method, dialect: true, new() { NativeTarget = NativeTarget.LinuxArm64 });
        NativeSymbol symbol = Assert.Single(result.NativeObject!.Symbols);
        var body = result.NativeObject.Image.AsSpan(symbol.Offset, symbol.Size).ToArray();
        return [.. Enumerable.Range(0, body.Length / 4).Select(i =>
            BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(i * 4)))];
    }

    [Theory]
    [InlineData(0x3DC00CC3u, 0x3DC008C3u)] // Load the third vector twice.
    [InlineData(0x6EA06840u, 0x6EA06860u)] // Accumulate the wrong lanes.
    [InlineData(0x6EA02800u, 0x4EA02800u)] // Sign-extend only the first pair.
    [InlineData(0x9E660005u, 0x9E660025u)] // Move from a different D register.
    [InlineData(0x8B234806u, 0x8B234006u)] // Index in bytes instead of words.
    public void DecoderRejectsPartialEditsToAPackedSum(uint original, uint mutation)
    {
        ImmutableArray<uint> words = Words(Sum);
        int index = words.IndexOf(original);
        Assert.True(index >= 0);
        Assert.Throws<InvalidDataException>(() => Arm64Instruction.DecodeBody(words.SetItem(index, mutation).AsSpan(), true));
    }

    [Fact]
    public void CannotBranchPastTheFirstLoad()
    {
        ImmutableArray<uint> words = Words(Sum);
        int start = words.IndexOf(0x8B234806);
        Assert.True(start > 1);
        int jump = start - 1;
        ImmutableArray<uint> changed = words.SetItem(jump, 0x54000063); // b.lo pc + 12
        Assert.Throws<InvalidDataException>(() => Arm64Instruction.DecodeBody(changed.AsSpan(), true));
        for (int length = 1; length < 12; length++)
        {
            Assert.Throws<InvalidDataException>(() => Arm64Instruction.DecodeBody(words.AsSpan(start, length), true));
        }
    }

    [Fact]
    public void UnsignedInputsCannotSilentlyUseASignedReduction()
    {
        ImmutableArray<uint> words = Words(Sum);
        Assert.Contains(Arm64Instruction.DecodeBody(words.AsSpan(), true), op => op.Operation == Arm64Operation.SumUnsigned);
        ImmutableArray<uint> signed = [.. words.Select(w => w is 0x6EA02800 or 0x6EA02821 or 0x6EA06840 or 0x6EA06861
            ? w & ~0x20000000u : w)];
        Assert.Contains(Arm64Instruction.DecodeBody(signed.AsSpan(), true), op => op.Operation == Arm64Operation.SumSigned);
        WithVerifiedSource(Source(Sum), verifier =>
        {
            verifier.VerifyArm64(words);
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyArm64(signed));
            Assert.Equal("ZPH5001", error.Code);
            Assert.Contains("signedness", error.Message);
        });
    }

    [Theory]
    [InlineData(0x710040BFu, 0x71003CBFu)] // Read sixteen elements with only fifteen left.
    [InlineData(0x11004063u, 0x11003C63u)] // Advance fifteen elements.
    [InlineData(0x8B050042u, 0xCB050042u)] // Subtract the contribution.
    public void ChecksTheThresholdStrideAndUpdatedTotal(uint original, uint mutation)
    {
        ImmutableArray<uint> words = Words(Sum);
        int index = words.IndexOf(original);
        Assert.True(index >= 0);
        WithVerifiedSource(Source(Sum), verifier =>
        {
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyArm64(words.SetItem(index, mutation)));
            Assert.Equal("ZPH5002", error.Code);
        });
    }

    [Theory]
    [InlineData(0x4F00E544u, 0x4F00E564u, "ZPH5002")] // Count byte 11.
    [InlineData(0x6E248C63u, 0x6E248C43u, "ZPH5001")] // Compare the wrong vector.
    [InlineData(0x2E20B800u, 0x4E31B800u, "ZPH5001")] // Skip the mask negation.
    [InlineData(0x710100BFu, 0x7100FCBFu, "ZPH5002")] // Read past the buffer.
    public void ValidatesCountAgainstAnArbitraryScalarStep(uint original, uint mutation, string code)
    {
        ImmutableArray<uint> words = Words(Count);
        int index = words.IndexOf(original);
        Assert.True(index >= 0);
        WithVerifiedSource(Source(Count), verifier =>
        {
            verifier.VerifyArm64(words);
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyArm64(words.SetItem(index, mutation)));
            Assert.Equal(code, error.Code);
        });
    }

    [Fact]
    public void EveryBitOfTheArmSearchGroupIsRequired()
    {
        ImmutableArray<uint> words = Words(Search);
        int at = words.IndexOf(0x8B234006);
        Assert.True(at > 0);
        Arm64Instruction op = Arm64Instruction.DecodeBody(words.AsSpan(), true)[at];
        Assert.Equal(Arm64Operation.FindByte, op.Operation);
        uint[] group = words.AsSpan(at, op.Words).ToArray();
        for (int i = 0; i < group.Length; i++)
        {
            for (int bit = 0; bit < 32; bit++)
            {
                group[i] ^= 1u << bit;
                Assert.Throws<InvalidDataException>(() => Arm64Instruction.DecodeBody(group, true));
                group[i] ^= 1u << bit;
            }
        }
    }

    [Theory]
    [InlineData(0x710100BFu, 0x7100FCBFu)] // Short input.
    [InlineData(0x54000060u, 0x54000061u)] // Skip on a match.
    [InlineData(0x0B050060u, 0x0B030060u)] // Return twice the cursor.
    [InlineData(0x11010063u, 0x11010463u)] // Skip 65 bytes.
    public void SearchProvesBoundsSkipAndFirstMatch(uint original, uint mutation)
    {
        ImmutableArray<uint> words = Words(Search);
        int at = words.IndexOf(original);
        Assert.True(at >= 0);
        WithVerifiedSource(Source(Search), verifier =>
        {
            verifier.VerifyArm64(words);
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyArm64(words.SetItem(at, mutation)));
            Assert.Equal("ZPH5002", error.Code);
        });
    }

    [Fact]
    public void SearchMustSimulateSourceReturnsAsWellAsAdvances()
    {
        ImmutableArray<uint> words = Words(Search);
        string different = Search[..Search.IndexOf("ensures", StringComparison.Ordinal)] +
            Search[Search.IndexOf('{')..].Replace("return i;", "return i + 1;");
        WithVerifiedSource(Source(different), verifier =>
        {
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyArm64(words));
            Assert.Equal("ZPH5002", error.Code);
        });
    }
}
