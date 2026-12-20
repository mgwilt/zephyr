using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class Arm64Tests() : NativeVerificationTest(NativeTarget.LinuxArm64)
{
    private static readonly VerificationOptions s_native = new() { NativeTarget = NativeTarget.LinuxArm64 };

    [Theory]
    [InlineData("""
        static model int Abs(int n) => n < 0 ? -n : n;
        static model int Limit(int n) => Abs(n) > 100 ? 100 : Abs(n);
        static verified int Pair(int left, int right) => Limit(left) + Limit(right);
        """)]
    [InlineData("""
        static model long Extend(sbyte value) => value;
        static verified long Combine(long prefix, sbyte lo, sbyte hi) => prefix + Extend(lo) + (Extend(hi) << 8);
        """)]
    [InlineData("""
        static model int Fixed() => 42;
        static verified int Add(int value) => value + Fixed();
        """)]
    [InlineData("""
        static model byte Scrub(byte value) => value < 32 ? (byte)32 : value;
        [Total] static verified void Filter(Span<byte> data)
            modifies data;
            ensures ForAll(data, old(data), (after, before) => after == Scrub(before));
        {
            for (int i = 0; i < data.Length; i++) data[i] = Scrub(data[i]);
        }
        """)]
    public void InlinesScalarModelsIntoSelfContainedMachineCode(string methods)
    {
        VerificationResult result = Pass(methods, dialect: true, s_native);
        foreach (NativeSymbol symbol in result.NativeObject!.Symbols)
        {
            ReadOnlySpan<byte> body = result.NativeObject.Image.AsSpan(symbol.Offset, symbol.Size);
            for (int i = 0; i < body.Length; i += 4)
            {
                uint instruction = BinaryPrimitives.ReadUInt32LittleEndian(body[i..]);
                Assert.NotEqual(0x94000000u, instruction & 0xFC000000u); // BL
                Assert.NotEqual(0x14000001u, instruction); // B to next instruction
            }
        }
    }

    [Fact]
    public void NativeHeaderListsCallerRequirementsWithoutSourceTrivia()
    {
        const string code = """
            static verified int At(ReadOnlySpan<int> values, int index)
                requires index >= 0 /* compiler notes */ && index < values.Length;
                => values[index];
            """;
        string header = Pass(code, dialect: true, s_native).NativeObject!.Header;
        Assert.Contains("/* arg0 = values, arg1 = index */", header);
        Assert.Contains("/* requires index >= 0 && index < values.Length */", header);
        Assert.DoesNotContain("compiler notes", header);
    }

    [Theory]
    [InlineData(0xD65F0000u)] // RET x0
    [InlineData(0x14000000u)] // B .
    [InlineData(0x17FFFFFFu)] // B .-4
    [InlineData(0x14000002u)] // branch beyond the last instruction
    [InlineData(0xF9400000u)] // LDR x0, [x0]
    [InlineData(0x0B010013u)] // ADD w19, w0, w1
    [InlineData(0x94000001u)] // BL
    [InlineData(0xD4000001u)] // SVC
    public void RejectsUnmodeledWords(uint word) =>
        Assert.Throws<InvalidDataException>(() => Arm64Instruction.Decode(word, 0, 2));

    [Fact]
    public void IndependentValidatorCatchesAChangedInstructionEvenWithoutEnsures()
    {
        const string Code = "class C { static verified int Add(int x, int y) => x + y; }";
        WithVerifiedSource(Code, verifier =>
        {
            verifier.VerifyArm64([0x0B010000, 0xD65F03C0]); // ADD w0, w0, w1; RET
            VerificationFailure error = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyArm64([0x4B010000, 0xD65F03C0])); // SUB w0, w0, w1; RET
            Assert.Equal("ZPH5002", error.Code);
            Assert.NotNull(error.Witness);
        });
    }

    [Theory]
    [InlineData(1, 0x52800041u)] // Replace 1 by 2.
    [InlineData(4, 0x54FFFFAAu)] // Branch on greater than or equal instead of greater than.
    public void ChecksEveryNativeBackEdgeAgainstTheSource(int index, uint replacement)
    {
        const string Code = """
            class C
            {
                [Zephyr.Total] static verified int Reduce(int n) requires n >= 0;
                {
                    while (n > 0)
                    {
                        invariant n >= 0;
                        decreases n;
                        n--;
                    }
                    return n;
                }
            }
            """;
        WithVerifiedSource(Code, verifier =>
        {
            // B guard, MOV w1,#1, SUB w0,w0,w1, CMP w0,wzr, B.GT body, RET
            uint[] words = [0x14000003, 0x52800021, 0x4B010000, 0x6B1F001F, 0x54FFFFAC, 0xD65F03C0];
            verifier.VerifyArm64([.. words]);
            words[index] = replacement;
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyArm64([.. words]));
            Assert.Equal("ZPH5002", error.Code);
            Assert.Contains("after an iteration", error.Message);
        });
    }

    [Fact]
    public void PreservesALoopCarriedAccumulatorThroughOptimization()
    {
        var result = Pass("""
            [Total] static verified int Cost(int steps)
                requires steps >= 0 && steps <= int.MaxValue / 3;
                ensures result == 3 * steps;
            {
                int cost = 0;
                for (int i = 0; i < steps; i++)
                {
                    invariant cost == 3 * i;
                    cost = checked(cost + 3);
                }
                return cost;
            }
            """, dialect: true, s_native);
        Assert.Contains(result.Methods.Single().Obligations, item =>
            item.Layer == "arm64" && item.Description.Contains("after an iteration"));
    }

    [Theory]
    [InlineData(0x38214802u, "ZPH2005")] // Index by the length register.
    [InlineData(0x3822481Fu, "ZPH5002")] // Store zero in place of the requested byte.
    [InlineData(0x38224822u, "ZPH5001")] // The base is no longer a span parameter.
    [InlineData(0x78225802u, "ZPH5001")] // Try a halfword write.
    public void DetectsBadMemoryAccessInTheActualInstruction(uint changed, string code)
    {
        const string Source = """
            using System;
            class C
            {
                static verified void Write(Span<byte> data, int i)
                    requires i >= 0 && i < data.Length;
                    modifies data;
                {
                    data[i] = (byte)i;
                }
            }
            """;
        WithVerifiedSource(Source, verifier =>
        {
            verifier.VerifyArm64([0x38224802, 0xD65F03C0]); // STRB w2,[x0,w2,UXTW], RET
            VerificationFailure error = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyArm64([changed, 0xD65F03C0]));
            Assert.Equal(code, error.Code);
            if (code == "ZPH5002")
            {
                Assert.Equal("data", error.Witness!["$buffer"]);
                Assert.Equal("0", error.Witness["$arm64Element"]);
            }
        });
    }

    [Fact]
    public void RefusesAStoreThroughAReadOnlyParameter()
    {
        WithVerifiedSource("using System; class C { static verified void F(ReadOnlySpan<byte> src) { } }", verifier =>
        {
            VerificationFailure error = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyArm64([0x383F481F, 0xD65F03C0]));
            Assert.Equal("ZPH5001", error.Code);
        });
    }
}
