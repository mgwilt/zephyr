using System;
using System.IO;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NativeBinaryPrimitiveTests() : NativeVerificationTest(NativeTarget.LinuxArm64)
{
    private const string Read = """
        using System;
        using System.Buffers.Binary;

        class Packet
        {
            static verified uint Read(ReadOnlySpan<byte> data)
                requires data.Length >= 4;
                => BinaryPrimitives.ReadUInt32BigEndian(data);
        }
        """;

    [Theory]
    [InlineData(0xF87F4802u, 0x5AC00840u, "ZPH5002")] // Load eight bytes from a four-byte field.
    [InlineData(0xB87F5802u, 0x5AC00840u, "ZPH5001")] // Use an element index on byte storage.
    [InlineData(0xB87F4802u, 0x5AC00440u, "ZPH5002")] // Reverse each halfword separately.
    [InlineData(0xB83F4802u, 0x5AC00840u, "ZPH5001")] // Store through a read-only view.
    public void Arm64ValidatesTheDecodedTransferAndByteOrder(uint access, uint reverse, string code)
    {
        WithVerifiedSource(Read, verifier =>
        {
            verifier.VerifyArm64([0xB87F4802, 0x5AC00840, 0xD65F03C0]);
            var failure = Assert.Throws<VerificationFailure>(() => verifier.VerifyArm64([access, reverse, 0xD65F03C0]));
            Assert.Equal(code, failure.Code);
        });
    }

    [Theory]
    [InlineData("488B040A0FC8", "ZPH5002")] // Eight-byte load.
    [InlineData("8B048A0FC8", "ZPH5001")] // Scaled index.
    [InlineData("8B040A86C4", "ZPH5002")] // XCHG AL, AH does not reverse EAX.
    [InlineData("8B040A", "ZPH5002")] // Missing BSWAP.
    [InlineData("89040A0FC8", "ZPH5001")] // Store into a read-only view.
    public void X64ValidatesTheDecodedTransferAndByteOrder(string operation, string code)
    {
        static byte[] Body(string operation) => Convert.FromHexString("4889FAB900000000" + operation + "C3");

        WithVerifiedSource(Read, verifier =>
        {
            verifier.VerifyX64([.. Body("8B040A0FC8")]);
            var failure = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64([.. Body(operation)]));
            Assert.Equal(code, failure.Code);
        });
    }

    [Theory]
    [InlineData("4886C4")] // REX changes the byte register.
    [InlineData("0FC9")] // A different BSWAP destination.
    [InlineData("8B044A")] // Neither a byte nor a word index.
    [InlineData("8B040B")] // A different base register.
    public void X64RejectsOtherRegisterAndAddressForms(string hex) =>
        Assert.Throws<InvalidDataException>(() => X64Instruction.Decode(Convert.FromHexString(hex)));

    [Fact]
    public void AShortTryWriteMustNotStoreEvenTheFirstByte()
    {
        const string Write = """
            using System;
            class Packet
            {
                static verified bool Write(Span<byte> data, long value)
                    modifies data;
                    => System.Buffers.Binary.BinaryPrimitives.TryWriteInt64LittleEndian(data, value);
            }
            """;
        WithVerifiedSource(Write, verifier =>
        {
            // cmp w1, #8 / b.lo skip / str x2, [x0, wzr, uxtw] / cset w0, hs / ret
            verifier.VerifyArm64([0x7100203F, 0x54000043, 0xF83F4802, 0x1A9F37E0, 0xD65F03C0]);
            var failure = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyArm64([0x71001C3F, 0x54000043, 0xF83F4802, 0x1A9F37E0, 0xD65F03C0]));
            Assert.Equal("ZPH5002", failure.Code);
            Assert.Equal("7", failure.Witness!["data.Length"]);
        });
    }
}
