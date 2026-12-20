using System;
using System.Collections.Immutable;
using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NativeSpanComparisonTests() : NativeVerificationTest(NativeTarget.LinuxArm64)
{
    private const string Same = """
        [Total, NoAlloc, Pure]
        static verified bool Same(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
            => left.SequenceEqual(right);
        """;

    private const string Name = """
        [Total, NoAlloc, Pure]
        static verified bool Match(ReadOnlySpan<byte> name)
            => name.SequenceEqual("read"u8);
        """;

    private static string Source(string method) => "using System; using Zephyr; class C { " + method + " }";

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void HandlesShortInputsAndExcludesTheImplicitTerminator(NativeTarget target) =>
        Pass("""
            [Total, Pure, NoAlloc]
            static verified bool IsMarker(ReadOnlySpan<byte> row, int start)
                requires start >= 0 && start <= row.Length;
                ensures result == row[start..].EndsWith("REVIEW\n"u8);
                => row[start..].EndsWith("REV"u8 + "IEW\n"u8);

            [Total, Pure, NoAlloc]
            static verified bool IsPublish(ReadOnlySpan<byte> name)
                ensures result == name.SequenceEqual("tools.publish"u8);
                => name.SequenceEqual("tools.publish"u8);

            [Total, Pure, NoAlloc]
            static verified bool Empty(ReadOnlySpan<byte> name)
                ensures result == name.IsEmpty;
                => name.SequenceEqual(""u8);

            [Total, Pure, NoAlloc]
            static verified bool EmptySuffix(ReadOnlySpan<byte> name)
                ensures result;
                => name.EndsWith(""u8);
            """, true, new() { NativeTarget = target });

    [Theory]
    [InlineData(NativeTarget.LinuxArm64, "read")]
    [InlineData(NativeTarget.LinuxX64, "read")]
    [InlineData(NativeTarget.LinuxArm64, "0123456789ABCDEFG")]
    [InlineData(NativeTarget.LinuxX64, "0123456789ABCDEFG")]
    public void ComparesDynamicOffsetsForBothTableAndCallerMemory(NativeTarget target, string table) =>
        // The longer table crosses the threshold for a generated loop.
        Pass($$"""
            [Total, Pure, NoAlloc]
            static verified bool Name(ReadOnlySpan<byte> value, int start)
                requires start >= 0 && start <= {{table.Length}};
                ensures result == value.SequenceEqual("{{table}}"u8[start..]);
                => value.SequenceEqual("{{table}}"u8[start..]);

            [Total, Pure, NoAlloc]
            static verified bool Tail(ReadOnlySpan<byte> value)
                ensures result == "{{table}}"u8.EndsWith(value);
                => "{{table}}"u8.EndsWith(value);

            [Total, Pure, NoAlloc]
            static verified bool Offset(int a, int b)
                requires a >= 0 && a <= {{table.Length}} && b >= 0 && b <= {{table.Length}};
                ensures result == (a == b);
                => "{{table}}"u8[a..].SequenceEqual("{{table}}"u8[b..]);
            """, true, new() { NativeTarget = target });

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void VerifiesAllIterationsIncludingOverlappingSlices(NativeTarget target) =>
        Pass("""
            [Total, Pure, NoAlloc]
            static verified bool Shared(ReadOnlySpan<short> a, int start, int end)
                requires 0 <= start && start <= end && end <= a.Length;
                ensures result == PrefixEquals(a[start..], a[..end]);
                => a[start..].StartsWith(a[..end]);

            [Total, Pure, NoAlloc]
            static verified bool Equal(ReadOnlySpan<ulong> a, ReadOnlySpan<ulong> b)
                requires a.Length > 0 && b.Length > 0;
                ensures result == (a.Length == b.Length && PrefixEquals(a[1..], b[..^1]));
                => a[1..].SequenceEqual(b[..^1]);

            [Total, Pure, NoAlloc]
            static verified bool Suffix(ReadOnlySpan<char> data, ReadOnlySpan<char> suffix)
                ensures result == (data.Length >= suffix.Length &&
                    PrefixEquals(data[(data.Length - suffix.Length)..], suffix));
                => data.EndsWith(suffix);
            """, true, new() { NativeTarget = target });

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void ComparesSignedBytesAndAllBitsOfATableWord(NativeTarget target) =>
        Pass("""
            [Total, Pure, NoAlloc]
            static verified bool Code(Span<sbyte> data, sbyte value)
                ensures result == (data.Length > 0 && data[^1] == value);
                => data.EndsWith(value);

            [Total, Pure, NoAlloc]
            static verified bool Words(ReadOnlySpan<long> data)
                ensures result == (data.Length == 3 && data[0] == long.MinValue && data[1] == 906 && data[2] == -1);
            {
                ReadOnlySpan<long> words = [long.MinValue, 906, -1];
                return words.SequenceEqual(data);
            }
            """, true, new() { NativeTarget = target });

    [Fact]
    public void RejectsAComparisonThatReversesItsMismatchTest()
    {
        ImmutableArray<uint> words = Arm64Words(Same);
        Arm64Instruction[] body = Arm64Instruction.DecodeBody(words.AsSpan(), allowLoop: true);
        int select = Array.FindIndex(body, instruction => instruction.Operation == Arm64Operation.Select);
        Assert.True(select >= 0);
        WithVerifiedSource(Source(Same), verifier =>
        {
            verifier.VerifyArm64(words);
            var error = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyArm64(words.SetItem(select, words[select] ^ (1u << 12))));
            Assert.Equal("ZPH5002", error.Code);
            Assert.Contains("comparison continues", error.Message);
        });
    }

    [Fact]
    public void RejectsAnEarlyExitEvenWithoutAPostcondition()
    {
        byte[] bytes = EmitBody(Same, NativeTarget.LinuxX64);
        X64Instruction[] code = X64Instruction.Decode(bytes, allowLoop: true);
        X64Instruction back = code.First(op => op.Operation == X64Operation.BranchIf && op.Condition == 15);
        WithVerifiedSource(Source(Same), verifier =>
        {
            verifier.VerifyX64([.. bytes]);
            Assert.Equal(0x0F, bytes[back.Offset]);
            bytes[back.Offset + 1] ^= 1;
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64([.. bytes]));
            Assert.Equal("ZPH5002", error.Code);
        });
    }

    [Fact]
    public void RejectsAPrefixLengthGuardSubstitutedForExactEquality()
    {
        ImmutableArray<uint> words = Arm64Words(Name);
        int branch = Array.FindIndex(Arm64Instruction.DecodeBody(words.AsSpan(), allowLoop: false),
            op => op.Operation == Arm64Operation.BranchConditional && op.Test == 1);
        Assert.True(branch >= 0);
        WithVerifiedSource(Source(Name), verifier =>
        {
            verifier.VerifyArm64(words);
            // b.ne becomes b.lo, so a longer name with a valid prefix
            // would return true. The source kernel has no postcondition.
            var error = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyArm64(words.SetItem(branch, words[branch] ^ 2u)));
            Assert.Equal("ZPH5002", error.Code);
        });
    }
}
