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

    private const string Outside = """
        [Total, Pure, NoAlloc]
        static verified int Find(ReadOnlySpan<short> data) => data.LastIndexOfAnyExceptInRange((short)-1, (short)2);
        """;

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    [InlineData(NativeTarget.MacOSArm64)]
    public void MatchesSignedUnsignedAndExcludedElements(NativeTarget target) =>
        Pass("""
            [Total, Pure, NoAlloc]
            static verified int Negative(ReadOnlySpan<sbyte> data, sbyte low, sbyte high)
                requires low <= high;
                ensures result >= -1 && result < data.Length;
                ensures result < 0 || data[result] >= low && data[result] <= high;
                ensures ForAll(data, (i, x) => i <= result || x < low || x > high);
                => data.LastIndexOfAnyInRange(low, high);

            [Total, Pure, NoAlloc]
            static verified int Wide(Span<ulong> data, ulong low, ulong high)
                requires low <= high;
                ensures result < 0 || data[result] < low || data[result] > high;
                => data.IndexOfAnyExceptInRange(low, high);

            [Total, Pure, NoAlloc]
            static verified bool Signed(Span<long> data, long low, long high)
                requires low <= high;
                ensures result == ForAll(data, x => low <= x && x <= high);
                => !data.ContainsAnyExceptInRange(low, high);

            [Total, Pure, NoAlloc]
            static verified int Text(ReadOnlySpan<char> data, int start)
                requires start >= 0 && start <= data.Length;
                ensures result >= -1 && result < data.Length - start;
                ensures result < 0 || data[start + result] != ' ' && data[start + result] != 9 && data[start + result] != 10;
                => data[start..].IndexOfAnyExcept(' ', (char)9, (char)10);

            [Total, Pure, NoAlloc]
            static verified bool Table(byte low, byte high)
                requires low <= high;
                ensures result == (low <= 'a' && 'a' <= high || low <= 'z' && 'z' <= high);
                => "az"u8.ContainsAnyInRange(low, high);

            [Total, Pure, NoAlloc]
            static verified int Empty(byte a, byte b)
                ensures result == -1;
                => ""u8.IndexOfAnyExceptInRange(a, b);

            [Total, Pure, NoAlloc]
            static verified bool Allowed(ReadOnlySpan<int> data)
                ensures result == ForAll(data, x => x == 1 || x == 2);
                => !data.ContainsAnyExcept(1, 2);
            """, true, new() { NativeTarget = target });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void RejectsAnInvertedRangeEndpointOnEitherArchitecture(int endpoint)
    {
        const string Code = "using System; using Zephyr; class C { " + Outside + " }";
        ImmutableArray<uint> words = Arm64Words(Outside);
        Arm64Instruction[] body = Arm64Instruction.DecodeBody(words.AsSpan(), allowLoop: true);
        int index = Enumerable.Range(0, body.Length).Where(i => body[i].Operation == Arm64Operation.Select).ElementAt(endpoint);
        WithVerifiedSource(Code, verifier =>
        {
            var failure = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyArm64(words.SetItem(index, words[index] ^ (1u << 12))));
            Assert.Equal("ZPH5002", failure.Code);
        });

        byte[] bytes = EmitBody(Outside, NativeTarget.LinuxX64);
        var comparison = X64Instruction.Decode(bytes, allowLoop: true)
            .Where(op => op.Operation == X64Operation.Select).ElementAt(endpoint);
        Assert.Equal(0x0F, bytes[comparison.Offset]);
        bytes[comparison.Offset + 1] ^= 1;
        WithVerifiedSource(Code, verifier =>
        {
            var failure = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64([.. bytes]));
            Assert.Equal("ZPH5002", failure.Code);
        });
    }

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
