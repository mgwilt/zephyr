using System;
using System.Collections.Immutable;
using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NativeSpanSearchTests() : NativeVerificationTest(NativeTarget.LinuxArm64)
{
    private const string First = """
        [Total, Pure, NoAlloc]
        static verified int Find(ReadOnlySpan<byte> data, byte key) => data.IndexOf(key);
        """;

    private const string Source = "using System; using Zephyr; class C { " + First + " }";

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    [InlineData(NativeTarget.MacOSArm64)]
    public void ChecksAllBitsAndBothDirectionsAtDynamicOffsets(NativeTarget target) =>
        Pass("""
            [Total, Pure, NoAlloc]
            static verified int Reverse(ReadOnlySpan<int> data, int start, int first, int second)
                requires start >= 0 && start <= data.Length;
                ensures result >= -1 && result < data.Length - start;
                ensures result < 0 || data[start + result] == first || data[start + result] == second;
                ensures ForAll(data[start..], (i, value) => i <= result || value != first && value != second);
                => data[start..].LastIndexOfAny(first, second);

            [Total, Pure, NoAlloc]
            static verified int Wide(Span<ulong> data, ulong a, ulong b, ulong c)
                ensures result >= -1 && result < data.Length;
                => data.IndexOfAny(a, b, c);

            [Total, Pure, NoAlloc]
            static verified int Negative(ReadOnlySpan<sbyte> data)
                ensures result >= -1;
                => data.IndexOf((sbyte)-1);

            [Total, Pure, NoAlloc]
            static verified bool Duplicate(ReadOnlySpan<char> line, char key)
                ensures result == (line.LastIndexOf(key) > line.IndexOf(key));
                => line.IndexOf(key) != line.LastIndexOf(key);
            """, true, new() { NativeTarget = target });

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void HandlesTablesAndMixedLoops(NativeTarget target) =>
        Pass("""
            [Total, Pure, NoAlloc]
            static verified bool Allowed(byte op)
                ensures result == (op == 'r' || op == 'w' || op == 'd');
                => "rwd"u8.Contains(op);

            [Total, Pure, NoAlloc]
            static verified int Table(int start, byte op)
                requires start >= 0 && start <= 5;
                ensures result >= -1 && result < 5 - start;
                => "abcde"u8[start..].IndexOf(op);

            [Total, Pure, NoAlloc]
            static verified int Empty(byte key)
                ensures result == -1;
                => ""u8.LastIndexOfAny(key, key);

            [Total, Pure, NoAlloc]
            static verified bool Command(ReadOnlySpan<byte> data)
                ensures result == (data.StartsWith("comm"u8) && data.ContainsAny((byte)9, (byte)32));
                => data.StartsWith("comm"u8) && data.ContainsAny((byte)9, (byte)32);
            """, true, new() { NativeTarget = target });

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void DerivesASecondSearchWindowFromTheDecodedFirstPosition(NativeTarget target)
    {
        var report = Pass("""
            [Total, Pure, NoAlloc]
            static verified int Split(ReadOnlySpan<byte> line)
                requires line.IndexOf((byte)'=') >= 0;
                ensures result >= -1;
                => line[(line.IndexOf((byte)'=') + 1)..].IndexOfAny((byte)9, (byte)32);
            """, true, new() { NativeTarget = target });
        Assert.Contains(Assert.Single(report.Methods).Obligations, o => o.Kind == "search" &&
            o.Description.Contains("decoded counter", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void InlinesAFrameworkSearchInAModel(NativeTarget target) =>
        Pass("""
            static model bool Has(ReadOnlySpan<byte> data, byte key) => data.Contains(key);

            [Total, Pure, NoAlloc]
            static verified bool Call(ReadOnlySpan<byte> data, byte key)
                ensures result == Exists(data, value => value == key);
                => Has(data, key);
            """, true, new() { NativeTarget = target });

    [Fact]
    public void AReverseScanCannotImplementFirstEvenWithoutAContract()
    {
        ImmutableArray<uint> wrong = Arm64Words(First.Replace("IndexOf", "LastIndexOf"));
        WithVerifiedSource(Source, verifier =>
        {
            var failure = Assert.Throws<VerificationFailure>(() => verifier.VerifyArm64(wrong));
            Assert.Equal("ZPH5002", failure.Code);
            Assert.NotNull(failure.Witness);
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void RejectsAnInvertedMatchOrMissingSentinel(int selection)
    {
        ImmutableArray<uint> words = Arm64Words(First);
        Arm64Instruction[] body = Arm64Instruction.DecodeBody(words.AsSpan(), allowLoop: true);
        int index = Enumerable.Range(0, body.Length).Where(i => body[i].Operation == Arm64Operation.Select).ElementAt(selection);
        WithVerifiedSource(Source, verifier =>
        {
            verifier.VerifyArm64(words);
            var failure = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyArm64(words.SetItem(index, words[index] ^ (1u << 12))));
            Assert.Equal("ZPH5002", failure.Code);
        });
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(false, 12)]
    [InlineData(true, 15)]
    public void RejectsAnInvertedX64Condition(bool loop, int condition)
    {
        byte[] bytes = EmitBody(First, NativeTarget.LinuxX64);
        var code = X64Instruction.Decode(bytes, allowLoop: true);
        X64Operation operation = loop ? X64Operation.BranchIf : X64Operation.Select;
        var branch = Assert.Single(code, op => op.Operation == operation && op.Condition == condition);
        WithVerifiedSource(Source, verifier =>
        {
            verifier.VerifyX64([.. bytes]);
            Assert.Equal(0x0F, bytes[branch.Offset]);
            bytes[branch.Offset + 1] ^= 1;
            var failure = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64([.. bytes]));
            Assert.Equal("ZPH5002", failure.Code);
        });
    }
}
