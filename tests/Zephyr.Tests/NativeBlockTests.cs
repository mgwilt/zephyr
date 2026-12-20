using System;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NativeBlockTests() : NativeVerificationTest(NativeTarget.LinuxArm64)
{
    private const string Copy = """
        static verified void Copy(ReadOnlySpan<byte> src, Span<byte> dst)
            requires src.Length <= dst.Length;
            requires Disjoint(src, dst);
            modifies dst;
        {
            for (int i = 0; i < src.Length; i++)
            {
                dst[i] = src[i];
            }
        }
        """;

    private const string Mask = """
        static verified int Mask(Span<byte> data, int limit)
            requires limit >= 0 && limit <= data.Length;
            modifies data[..limit];
            ensures result == limit;
        {
            for (int i = 0; i < limit; i++)
            {
                data[i] = 42;
            }

            return limit;
        }
        """;

    private static string Source(string method) =>
        "using System; using static Zephyr.Contract; class C { " + method + " }";

    private static byte[] Body(NativeTarget target, string code = Copy)
    {
        var result = Pass(code, dialect: true, new() { NativeTarget = target });
        NativeSymbol symbol = Assert.Single(result.NativeObject!.Symbols);
        return result.NativeObject.Image.AsSpan(symbol.Offset, symbol.Size).ToArray();
    }

    private static ImmutableArray<uint> Words(string code = Copy)
    {
        byte[] body = Body(NativeTarget.LinuxArm64, code);
        return [.. Enumerable.Range(0, body.Length / 4).Select(i =>
            BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(i * 4)))];
    }

    [Theory]
    [InlineData(0x3CE44800u, 0x3CE44840u, "ZPH5002")] // Read the destination.
    [InlineData(0x3CA44840u, 0x3CA44800u, "ZPH5002")] // Overwrite the source.
    [InlineData(0x3CE44800u, 0x3CE14800u, "ZPH5002")] // Read at the end.
    [InlineData(0x11004084u, 0x11003C84u, "ZPH5002")] // Advance by fifteen.
    [InlineData(0x710040BFu, 0x71003CBFu, "ZPH5002")] // Read sixteen bytes with only fifteen left.
    [InlineData(0x710100BFu, 0x7100FCBFu, "ZPH5002")] // Last vector straddles the end.
    [InlineData(0x3CE44800u, 0x3CA44840u, "ZPH5001")] // Store before loading.
    [InlineData(0x3CA44840u, 0x38244845u, "ZPH5001")] // Mix a scalar store into a vector path.
    [InlineData(0x3CE44800u, 0xD65F03C0u, "ZPH5002")] // Return while there is input.
    public void Arm64ChecksEachDecodedTransferAndBothThresholds(uint original, uint changed, string code)
    {
        ImmutableArray<uint> words = Words();
        int index = words.IndexOf(original);
        Assert.True(index >= 0);
        WithVerifiedSource(Source(Copy), verifier =>
        {
            verifier.VerifyArm64(words);
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyArm64(words.SetItem(index, changed)));
            Assert.Equal(code, error.Code);
        });
    }

    [Theory]
    [InlineData(0x4F01E540u, 0x4F01E560u, "ZPH5002")] // Broadcast '+' instead of '*'.
    [InlineData(0x3CA34800u, 0x3CA24800u, "ZPH5002")] // Start store at the limit.
    [InlineData(0x710040BFu, 0x71003CBFu, "ZPH5002")] // Cross the end of the prefix.
    [InlineData(0x3CA34800u, 0x3CE34800u, "ZPH5001")] // Load changes the broadcast register.
    public void ChecksVectorFillEvenWithAnUnchangedReturnValue(uint original, uint replacement, string expected)
    {
        ImmutableArray<uint> words = Words(Mask);
        int index = words.IndexOf(original);
        Assert.True(index >= 0);
        WithVerifiedSource(Source(Mask), verifier =>
        {
            verifier.VerifyArm64(words);
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyArm64(words.SetItem(index, replacement)));
            Assert.Equal(expected, error.Code);
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(255)]
    public void BothDecodersRecoverTheEntireByte(int value)
    {
        string source = Mask.Replace("= 42;", $"= {value};");
        ImmutableArray<uint> words = Words(source);
        Arm64Instruction arm = words.Select((word, i) => Arm64Instruction.Decode(word, i, words.Length, allowLoop: true))
            .First(op => op.Operation == Arm64Operation.Broadcast);
        Assert.Equal(value, arm.RepeatedByte);
        var x64 = X64Instruction.Decode(Body(NativeTarget.LinuxX64, source), allowLoop: true);
        Assert.Equal((ulong)value * 0x01010101, x64.First(op => op.Operation == X64Operation.Broadcast).Constant);
    }

    [Fact]
    public void X64ChecksBroadcastAndRejectsAnEntryInTheMiddle()
    {
        byte[] bytes = Body(NativeTarget.LinuxX64, Mask);
        X64Instruction[] code = X64Instruction.Decode(bytes, allowLoop: true);
        int start = code.First(op => op.Operation == X64Operation.Broadcast).Offset;
        WithVerifiedSource(Source(Mask), verifier =>
        {
            verifier.VerifyX64([.. bytes]);
            bytes[start + 1] = 43;
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64([.. bytes]));
            Assert.Equal("ZPH5001", error.Code);
            bytes.AsSpan(start + 1, 4).Fill(43);
            error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64([.. bytes]));
            Assert.Equal("ZPH5002", error.Code);
        });
        int jump = code.First(op => op.Operation == X64Operation.Branch).Offset;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(jump + 1), start + 5 - (jump + 5));
        Assert.Throws<InvalidDataException>(() => X64Instruction.Decode(bytes, allowLoop: true));
    }

    [Theory]
    [InlineData(0x4F01E541u)] // Broadcast to v1.
    [InlineData(0x3CE44801u)] // Read q1.
    [InlineData(0x3CA44841u)] // Write q1.
    [InlineData(0x3CE44BE0u)] // Use sp.
    [InlineData(0x3CE45800u)] // Multiply the offset by sixteen.
    [InlineData(0x3CE46800u)] // Unextended X index.
    [InlineData(0x1100049Fu)] // Write wsp.
    [InlineData(0x510007E4u)] // Read wsp.
    [InlineData(0x710007FFu)] // Compare wsp.
    [InlineData(0x11400484u)] // Shifted immediate.
    public void Arm64RejectsOtherForms(uint word) =>
        Assert.Throws<InvalidDataException>(() => Arm64Instruction.Decode(word, 0, 1));

    [Fact]
    public void ScalarLoopDoesNotAssumeDisjointStorage()
    {
        string aliases = Copy.Replace("requires Disjoint(src, dst);", "");
        ImmutableArray<uint> scalar = Words(aliases);
        Assert.DoesNotContain(0x3CE44800u, scalar);
        ImmutableArray<uint> parallel = Words();
        WithVerifiedSource(Source(aliases), verifier =>
        {
            verifier.VerifyArm64(scalar);
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyArm64(parallel));
            Assert.Equal("ZPH5002", error.Code);
            Assert.Contains("overlap", error.Message);
        });
    }

    [Fact]
    public void EveryByteMustMatchTheSourceEvenWhenTheScalarTailIsUnreachable()
    {
        string changed = Copy.Replace("requires src.Length <=", "requires src.Length == 16; requires src.Length <=")
            .Replace("dst[i] = src[i];", "dst[i] = i == 15 ? (byte)0 : src[i];");
        ImmutableArray<uint> block = Words();
        WithVerifiedSource(Source(changed), verifier =>
        {
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyArm64(block));
            Assert.Equal("ZPH5002", error.Code);
            Assert.Contains("after an iteration", error.Message);
        });
    }

    [Theory]
    [InlineData("F30F6F040B")] // Base rbx.
    [InlineData("F30F7F044A")] // Scale by two.
    [InlineData("F30F6F0C0A")] // Use xmm1.
    [InlineData("F30F6F04")] // Truncated.
    [InlineData("660F6F040A")] // Aligned load.
    public void X64RejectsOtherVectorForms(string hex) =>
        Assert.Throws<InvalidDataException>(() => X64Instruction.Decode(Convert.FromHexString(hex)));

    [Fact]
    public void X64UsesTheCompleteIndexAndRequiresALoadBeforeEveryStore()
    {
        byte[] bytes = Body(NativeTarget.LinuxX64);
        X64Instruction[] code = X64Instruction.Decode(bytes, allowLoop: true);
        int index = Array.FindIndex(code, op => op.Operation == X64Operation.LoadVector);
        Assert.Equal(5, code.Count(op => op.Operation == X64Operation.LoadVector));
        Assert.Equal(5, code.Count(op => op.Operation == X64Operation.StoreVector));
        int address = code[index - 1].Offset;
        Assert.Equal(0x44, bytes[address]); // mov ecx, r8d
        WithVerifiedSource(Source(Copy), verifier =>
        {
            verifier.VerifyX64([.. bytes]);
            bytes[address] = 0x4c; // mov rcx, r8 retains unspecified upper bits.
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64([.. bytes]));
            Assert.Equal("ZPH5002", error.Code);
            bytes[address] = 0x44;
            bytes[code[index].Offset + 2] = 0x7f; // Switch the load to a store.
            error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64([.. bytes]));
            Assert.Equal("ZPH5001", error.Code);
        });
    }
}
