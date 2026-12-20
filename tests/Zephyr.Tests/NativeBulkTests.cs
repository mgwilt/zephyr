using System;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NativeBulkTests() : NativeVerificationTest(NativeTarget.LinuxArm64)
{
    private const string Copy = """
        [Total, NoAlloc]
        static verified void Move(ReadOnlySpan<int> source, Span<int> target)
            requires source.Length <= target.Length;
            modifies target[..source.Length];
            ensures PrefixEquals(target, old(source));
            ensures UnchangedFrom(target, source.Length);
            => source.CopyTo(target);
        """;

    private const string Clear = """
        [Total, NoAlloc]
        static verified void Wipe(Span<byte> data)
            modifies data;
            ensures AllEqual(data, (byte)0);
            => data.Clear();
        """;

    private static string Source(string method) =>
        "using System; using Zephyr; using static Zephyr.Contract; class Subject { " + method + " }";

    [Theory]
    [InlineData("byte")]
    [InlineData("sbyte")]
    [InlineData("short")]
    [InlineData("ushort")]
    [InlineData("char")]
    [InlineData("int")]
    [InlineData("uint")]
    [InlineData("long")]
    [InlineData("ulong")]
    public void SupportsUnrestrictedOverlapAtEachIntegerWidth(string type)
    {
        foreach (NativeTarget target in new[] { NativeTarget.LinuxArm64, NativeTarget.LinuxX64 })
        {
            VerificationResult proof = Pass(Copy.Replace("int>", type + ">"), true, new() { NativeTarget = target });
            var obligations = proof.Methods.Single().Obligations;
            Assert.Contains(obligations, o => o.Description.Contains("unread source elements", StringComparison.Ordinal));
            Assert.Contains(obligations, o => o.Description.Contains("no earlier store aliases", StringComparison.Ordinal));
            Assert.Contains(obligations, o => o.Description.Contains("decreases by one", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(NativeTarget.MacOSArm64)]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void ACopyMayOverlapInEitherDirectionWithinOneParameter(NativeTarget target)
    {
        Pass("""
            [Total, NoAlloc]
            static verified void Move(Span<ulong> data, int from, int to, int count)
                requires from >= 0 && from <= data.Length && to >= 0 && to <= data.Length;
                requires count >= 0 && count <= data.Length - from && count <= data.Length - to;
                modifies data.Slice(to, count);
                ensures PrefixEquals(data[to..], old(data.Slice(from, count)));
                ensures UnchangedFrom(data, checked(to + count));
            {
                data.Slice(from, count).CopyTo(data[to..]);
            }
            """, true, new() { NativeTarget = target });
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void TryCopyReturnsFalseWithoutAStoreAndTrueOnAnExactFit(NativeTarget target)
    {
        Pass("""
            [Total, NoAlloc]
            static verified bool TryMove(ReadOnlySpan<ushort> source, Span<ushort> target)
                modifies target;
                ensures result == (source.Length <= target.Length);
                ensures !result || PrefixEquals(target, old(source));
                ensures UnchangedFrom(target, result ? source.Length : 0);
                => source.TryCopyTo(target);

            [Total, NoAlloc, Pure]
            static verified bool TooShort(ReadOnlySpan<int> source, Span<int> target)
                requires source.Length > target.Length;
                ensures !result;
                ensures UnchangedFrom(target, 0);
                => source.TryCopyTo(target);
            """, true, new() { NativeTarget = target });
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void FillValueIsReadOnceAndSurvivesAnInlinedCall(NativeTarget target)
    {
        Pass("""
            [Total, NoAlloc]
            private static verified void Set(Span<long> data, long value)
                modifies data;
                ensures AllEqual(data, value);
                => data.Fill(value);

            [Total, NoAlloc]
            public static verified long Fill(Span<long> data)
                requires data.Length > 1;
                modifies data[1..];
                ensures result == old(data[^1]);
                ensures data[0] == old(data[0]);
                ensures AllEqual(data[1..], old(data[^1]));
            {
                Set(data[1..], data[^1]);
                return data[1];
            }
            """, true, new() { NativeTarget = target });
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void ScalarLoopCanContainABulkStore(NativeTarget target)
    {
        Pass("""
            [Total, NoAlloc]
            static verified void Reset(Span<int> data)
                modifies data;
                ensures AllEqual(data, 0);
            {
                for (int i = 0; i < data.Length; i++)
                {
                    invariant AllEqual(data[..i], 0);
                    data.Slice(i, 1).Clear();
                }
            }
            """, true, new() { NativeTarget = target });
    }

    [Theory]
    [InlineData("source.CopyTo(target);", "ZPH2005")]
    [InlineData("source.TryCopyTo(target);", "ZPH2011")]
    [InlineData("target.Fill(1);", "ZPH2011")]
    public void NeverEmitsAnUnprovedTransfer(string statement, string expected)
    {
        VerificationResult result = Check($$"""
            static verified void Write(ReadOnlySpan<byte> source, Span<byte> target)
                requires target.Length > 0;
                modifies target[1..];
            { {{statement}} }
            """, true, new() { NativeTarget = NativeTarget.LinuxArm64 });
        Assert.Contains(result.Diagnostics, issue => issue.Code == expected);
        Assert.Null(result.NativeObject);
    }

    [Fact]
    public void Arm64RejectsTheWrongTraversalOrderAndAClobberedValue()
    {
        ImmutableArray<uint> words = Arm64Words(Copy);
        var code = Arm64Instruction.DecodeBody(words.AsSpan(), allowLoop: true);
        int direction = Array.FindIndex(code, op => op.Operation == Arm64Operation.BranchConditional && op.Test == 8);
        int store = Array.FindIndex(code, op => op.Operation == Arm64Operation.Store);
        Assert.True(direction >= 0 && store > direction);
        WithVerifiedSource(Source(Copy), verifier =>
        {
            verifier.VerifyArm64(words);
            // B.HI -> B.LS would overwrite a source cell before it was read.
            var error = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyArm64(words.SetItem(direction, words[direction] ^ 1u)));
            Assert.Equal("ZPH5002", error.Code);
            Assert.Contains("unread source", error.Message);
        });
        WithVerifiedSource(Source(Copy), verifier =>
        {
            var error = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyArm64(words.SetItem(store, words[store] | 31u)));
            Assert.Equal("ZPH5002", error.Code);
            Assert.Contains("all bits", error.Message);
        });
    }

    [Fact]
    public void Arm64RejectsEarlyExitAndAnEntryThatBypassesTheDecrement()
    {
        ImmutableArray<uint> words = Arm64Words(Clear);
        Arm64Instruction[] code = Arm64Instruction.DecodeBody(words.AsSpan(), allowLoop: true);
        int back = Array.FindIndex(code, op => op.Operation == Arm64Operation.BranchConditional && op.Displacement < 0);
        int skip = Array.FindIndex(code, op => op.Operation == Arm64Operation.BranchConditional && op.Displacement > 0);
        int store = Array.FindIndex(code, op => op.Operation == Arm64Operation.Store);
        Assert.True(skip >= 0 && store > skip && back > store);
        WithVerifiedSource(Source(Clear), verifier =>
        {
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyArm64(words.SetItem(back, words[back] ^ 1u)));
            Assert.Equal("ZPH5002", error.Code);
        });
        WithVerifiedSource(Source(Clear), verifier =>
        {
            uint interior = 0x54000000u | (uint)(store - skip) << 5;
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyArm64(words.SetItem(skip, interior)));
            Assert.Equal("ZPH5001", error.Code);
        });
    }

    [Fact]
    public void X64RejectsTheWrongTraversalOrderAndAReversedBackEdge()
    {
        byte[] bytes = Body(Copy, NativeTarget.LinuxX64);
        X64Instruction[] code = X64Instruction.Decode(bytes, allowLoop: true);
        X64Instruction direction = Assert.Single(code, op => op.Operation == X64Operation.BranchIf && op.Condition == 7);
        X64Instruction back = code.First(op => op.Operation == X64Operation.BranchIf && op.Condition == 5);
        foreach (var branch in new[] { direction, back })
        {
            WithVerifiedSource(Source(Copy), verifier =>
            {
                verifier.VerifyX64([.. bytes]);
                byte[] changed = [.. bytes];
                Assert.Equal(0x0F, changed[branch.Offset]);
                changed[branch.Offset + 1] ^= 1;
                var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64([.. changed]));
                Assert.Equal("ZPH5002", error.Code);
            });
        }
    }

    private static ImmutableArray<uint> Arm64Words(string method)
    {
        byte[] body = Body(method, NativeTarget.LinuxArm64);
        return [.. Enumerable.Range(0, body.Length / 4).Select(i =>
            BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(i * 4)))];
    }

    private static byte[] Body(string method, NativeTarget target)
    {
        VerificationResult result = Pass(method, true, new() { NativeTarget = target });
        NativeSymbol symbol = Assert.Single(result.NativeObject!.Symbols);
        return result.NativeObject.Image.AsSpan(symbol.Offset, symbol.Size).ToArray();
    }
}
