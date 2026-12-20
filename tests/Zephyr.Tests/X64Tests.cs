using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class X64Tests() : NativeVerificationTest(NativeTarget.LinuxX64)
{
    private static ImmutableArray<byte> Bytes(string hex) => [.. Convert.FromHexString(hex)];

    [Theory]
    [InlineData("48")] // Truncated prefix.
    [InlineData("48B800000000")] // Truncated movabs.
    [InlineData("C390")] // Decode past the first RET as well.
    [InlineData("E9FBFFFFFFC3")] // Branch to itself.
    [InlineData("E90100000089F8C3")] // Middle of mov.
    [InlineData("E901000000C3")] // Outside this body.
    [InlineData("0F8400000080C3")]
    [InlineData("4889FCC3")] // Stack pointer write.
    [InlineData("4889FBC3")] // Callee-saved RBX.
    [InlineData("4989FCC3")] // Callee-saved R12.
    [InlineData("4889442400C3")] // Write to the return address.
    [InlineData("4889442408C3")] // Write to caller's arguments.
    [InlineData("48894424F9C3")] // Unaligned spill.
    [InlineData("488B0424C3")] // Read the return address.
    [InlineData("488B442418C3")] // Read beyond argument eight.
    [InlineData("0FB6044AC3")] // Wrong index scale.
    [InlineData("488B04CBC3")] // Wrong base register.
    [InlineData("420FB6040AC3")] // REX.X changes the index.
    [InlineData("0F05C3")] // System call.
    [InlineData("E800000000C3")] // Call.
    [InlineData("FFE0")] // Indirect branch.
    public void RejectsInvalidInstructionStreams(string code) =>
        Assert.Throws<InvalidDataException>(() => X64Instruction.Decode(Convert.FromHexString(code)));

    [Theory]
    [InlineData("89F889F129C8C3", "ZPH5002")] // Subtract instead of add.
    [InlineData("89F889F101C8", "ZPH5001")] // Fall through.
    [InlineData("488B442408C3", "ZPH5001")] // Absent seventh argument.
    [InlineData("0F94C0C3", "ZPH5001")] // Read flags before a comparison.
    [InlineData("39C801C80F94C0C3", "ZPH5001")] // Arithmetic overwrote flags.
    [InlineData("488B4424F8C3", "ZPH5002")] // Return an uninitialized spill.
    public void RequiresDefinedRegistersAndControlFlow(string mutation, string code)
    {
        WithVerifiedSource("class C { static verified int Add(int x, int y) => x + y; }", verifier =>
        {
            verifier.VerifyX64(Bytes("89F889F101C8C3"));
            verifier.VerifyX64(Bytes("89F889F101C84889442480488B442480C3")); // Red zone boundary.
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64(Bytes(mutation)));
            Assert.Equal(code, error.Code);
            if (code == "ZPH5002")
            {
                Assert.Contains("$x64", error.Witness!.Keys);
            }
        });
    }

    [Fact]
    public void ReadsNarrowStackArgumentsWithoutUsingUnspecifiedBits()
    {
        WithVerifiedSource("""
            class C
            {
                static verified ulong Get(uint a, uint b, uint c, uint d, uint e, uint f, uint g, uint h) => h;
            }
            """, verifier =>
        {
            verifier.VerifyX64(Bytes("8B442410C3")); // mov eax,[rsp+16]
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64(Bytes("488B442410C3")));
            Assert.Equal("ZPH5002", error.Code);
        });
    }

    [Fact]
    public void LinearAccountingDoesNotNeedScratchSpills()
    {
        var result = Pass("""
            static verified ulong Sum(uint a, uint b, uint c, uint d, uint e, uint f, uint g, uint h)
                => (ulong)a + b + c + d + e + f + g + h;
            """, dialect: true, new() { NativeTarget = NativeTarget.LinuxX64 });
        NativeSymbol symbol = result.NativeObject!.Symbols.Single();
        X64Instruction[] code = X64Instruction.Decode(result.NativeObject.Image.AsSpan(symbol.Offset, symbol.Size));
        Assert.DoesNotContain(code, op => op.Operation == X64Operation.WriteSlot);
        Assert.Equal(2, code.Count(op => op.Operation == X64Operation.ReadSlot));
    }

    [Fact]
    public void RequiresZeroExtensionAroundSetcc()
    {
        WithVerifiedSource("class C { static verified bool Less(int x, int y) => x < y; }", verifier =>
        {
            verifier.VerifyX64(Bytes("89F889F139C8B8000000000F9CC0C3"));
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64(Bytes("89F889F139C80F9CC0C3")));
            Assert.Equal("ZPH5002", error.Code);
        });
    }

    [Theory]
    [InlineData("89F889F131D2F7F9C3")] // Missing sign extension.
    [InlineData("89F889F199F7F1C3")] // Unsigned operation.
    [InlineData("89F8B90000000099F7F9C3")] // Zero divisor.
    [InlineData("89F8B9FFFFFFFF99F7F9C3")] // Signed overflow at int.MinValue.
    public void ProvesThatDivisionCannotTrap(string mutation)
    {
        WithVerifiedSource("class C { static verified int Div(int n, int d) requires d > 0; => n / d; }", verifier =>
        {
            verifier.VerifyX64(Bytes("89F889F199F7F9C3"));
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64(Bytes(mutation)));
            Assert.Equal("ZPH5002", error.Code);
            Assert.Contains("Division", error.Message);
        });
    }

    [Theory]
    [InlineData("89D089F14889FA88040AC3", "ZPH2005")] // Index with length.
    [InlineData("89D04889D14889FA88040AC3", "ZPH5002")] // High index bits not cleared.
    [InlineData("89D089D14889F288040AC3", "ZPH5001")] // Non-pointer base.
    [InlineData("89D089D14889FA6689044AC3", "ZPH5001")] // Store a halfword.
    [InlineData("B80000000089D14889FA88040AC3", "ZPH5002")] // Wrong byte.
    public void ChecksMemoryAddressesPermissionsAndValues(string mutation, string code)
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
            verifier.VerifyX64(Bytes("89D089D14889FA88040AC3"));
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64(Bytes(mutation)));
            Assert.Equal(code, error.Code);
            if (mutation.StartsWith("B8", StringComparison.Ordinal))
            {
                Assert.Equal("data", error.Witness!["$buffer"]);
                Assert.Equal("0", error.Witness["$x64Element"]);
            }
        });
    }

    [Fact]
    public void RejectsStoresThroughAReadOnlyParameter()
    {
        WithVerifiedSource("using System; class C { static verified void F(ReadOnlySpan<byte> src) { } }", verifier =>
        {
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64(Bytes("4889FA88040AC3")));
            Assert.Equal("ZPH5001", error.Code);
        });
    }

    [Fact]
    public void ValidatesTheBackEdgeEvenWhenExitWouldAgree()
    {
        const string Method = """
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
            """;
        var result = Pass(Method, dialect: true, new() { NativeTarget = NativeTarget.LinuxX64 });
        NativeSymbol symbol = result.NativeObject!.Symbols.Single();
        byte[] body = result.NativeObject.Image.AsSpan(symbol.Offset, symbol.Size).ToArray();
        WithVerifiedSource("class C { " + Method + " }", verifier =>
        {
            verifier.VerifyX64([.. body]);
            X64Instruction backEdge = X64Instruction.Decode(body, allowLoop: true)
                .Single(op => op.Operation == X64Operation.BranchIf);
            Assert.Equal(15, backEdge.Condition); // jg body
            body[backEdge.Offset + 1] = 0x8d; // jge body
            var error = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64([.. body]));
            Assert.Equal("ZPH5002", error.Code);
            Assert.Contains("after an iteration", error.Message);
        });
    }
}
