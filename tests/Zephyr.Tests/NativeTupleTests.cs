using System;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NativeTupleTests() : NativeVerificationTest(NativeTarget.LinuxX64)
{
    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.MacOSArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void FlattensArgumentsAndPacksNaturallyAlignedResults(NativeTarget target)
    {
        const string Methods = """
            static verified (bool, sbyte, char, uint, long) Receipt(
                (sbyte Status, char Channel, uint Revision) request, (uint Approved, uint Head) review,
                bool acknowledged, long tick, bool canceled)
                => (request.Status == 0 && acknowledged && !canceled && request.Revision == review.Head &&
                    request.Revision == review.Approved, request.Status, request.Channel, request.Revision, tick);

            static verified (byte, short, uint, long) Pad((long, uint, short, byte) source)
                => (source.Item4, source.Item3, source.Item2, source.Item1);

            static verified (bool, bool, byte, sbyte, ushort, char, ulong) Seven(
                (bool, bool, byte, sbyte, ushort, char, ulong) args) => args;

            static verified (ulong, int, bool) Default() => default;
            static verified (byte, byte, bool) Three(byte x, byte y) => (y, x, x == y);
            """;
        VerificationResult result = Pass(Methods, dialect: true, new() { NativeTarget = target });
        Assert.Equal(5, result.NativeObject!.Symbols.Length);
        Assert.Contains("struct zephyr_Subject_Receipt_result", result.NativeObject.Header);
        Assert.Contains("int8_t arg0_item1, uint16_t arg0_item2, uint32_t arg0_item3", result.NativeObject.Header);
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void TupleCopiesFieldsDeconstructionAndCallsAreValueOperations(NativeTarget target) =>
        Pass("""
            static verified (int First, int Second) Flip((int First, int Second) p)
                ensures result == (p.Second, p.First);
            {
                var copy = p;
                (copy.First, copy.Second) = (copy.Second, copy.First);
                p = copy;
                return p;
            }

            static verified (sbyte A, ushort B) Add((sbyte A, ushort B) p)
            {
                p.A++;
                p.B--;
                return p;
            }

            static verified (long A, bool B) Update((long A, bool B) p)
            {
                p.A += 4L;
                p.B = !p.B;
                return p;
            }

            static model (bool Ok, int Cost) Rule((int Budget, int Request) p)
                => p is (>= 0, > 0) && p.Request <= p.Budget ? (true, p.Request) : default;

            static verified int Reserve(int budget, int request)
                requires budget >= 0;
                ensures result == budget - Rule((budget, request)).Cost;
            {
                var (ok, cost) = Rule((budget, request));
                return ok ? checked(budget - cost) : budget;
            }
            """, dialect: true, new() { NativeTarget = target });

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void KeepsEveryLiveFieldAcrossABackEdge(NativeTarget target) =>
        Pass("""
            [Total] static verified (int Used, int Remaining) Count((int Limit, int Available) state)
                requires state.Limit >= 0 && state.Available >= 0;
                ensures result.Used == (state.Limit < state.Available ? state.Limit : state.Available);
                ensures result.Remaining == state.Available - result.Used;
            {
                var progress = (Used: 0, Remaining: state.Available);
                while (progress.Used < state.Limit && progress.Remaining > 0)
                {
                    invariant progress.Used >= 0 && progress.Used <= state.Limit;
                    invariant progress.Remaining >= 0 && progress.Remaining == state.Available - progress.Used;
                    decreases progress.Remaining;
                    progress.Used++;
                    progress.Remaining--;
                }

                return progress;
            }
            """, dialect: true, new() { NativeTarget = target });

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void RejectsNineScalarArgumentsEvenIfGrouped(NativeTarget target)
    {
        VerificationResult result = Check("""
            static verified byte Last((int, int, int, int, int, int, int) state, (bool, byte) end) => end.Item2;
            """, dialect: true, new() { NativeTarget = target });
        Assert.Equal("ZPH5001", Assert.Single(result.Diagnostics).Code);
    }

    [Fact]
    public void Arm64DetectsChangedSecondResultRegister() =>
        WithVerifiedSource("class C { static verified (long A, long B) Pair() => (0L, 1L); }", verifier =>
        {
            verifier.VerifyArm64([0x52800000, 0x52800021, 0xD65F03C0]); // MOV w0, 0; MOV w1, 1; RET
            var error = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyArm64([0x52800000, 0x52800041, 0xD65F03C0]));
            Assert.Equal("ZPH5002", error.Code);
            Assert.Equal("2", error.Witness!["$arm64.B"]);
            Assert.Equal("1", error.Witness["$source.B"]);
        });

    [Fact]
    public void X64DetectsChangedSecondResultRegister() =>
        WithVerifiedSource("class C { static verified (long A, long B) Pair() => (0L, 1L); }", verifier =>
        {
            verifier.VerifyX64([.. Convert.FromHexString("B800000000BA01000000C3")]); // mov eax, 0; mov edx, 1; ret
            var error = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyX64([.. Convert.FromHexString("B800000000BA02000000C3")]));
            Assert.Equal("ZPH5002", error.Code);
            Assert.Equal("2", error.Witness!["$x64.B"]);
            Assert.Equal("1", error.Witness["$source.B"]);
        });

    [Fact]
    public void DistinguishesPaddingFromNoncanonicalFlags() =>
        WithVerifiedSource("class C { static verified (bool Ok, uint Count) Pair() => (false, 0U); }", verifier =>
        {
            verifier.VerifyX64([.. Convert.FromHexString("B800FFFFFFC3")]); // Fill the three padding bytes.
            var error = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyX64([.. Convert.FromHexString("B802FFFFFFC3")]));
            Assert.Equal("ZPH5002", error.Code);
            Assert.Contains("Ok", error.Message);
        });
}
