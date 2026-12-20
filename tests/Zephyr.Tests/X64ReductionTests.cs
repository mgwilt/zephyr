using System;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;
using Zephyr.Native;
using Zephyr.Verification;
using static Zephyr.Tests.NativeReductionTests;

namespace Zephyr.Tests;

public sealed class X64ReductionTests() : NativeVerificationTest(NativeTarget.LinuxX64)
{
    private static byte[] Code(string method)
    {
        var result = Pass(method, dialect: true, new() { NativeTarget = NativeTarget.LinuxX64 });
        NativeSymbol symbol = Assert.Single(result.NativeObject!.Symbols);
        return result.NativeObject.Image.AsSpan(symbol.Offset, symbol.Size).ToArray();
    }

    private static (int Start, int Length) Group(byte[] code)
    {
        X64Instruction[] instructions = X64Instruction.Decode(code, allowLoop: true);
        X64Instruction op = Assert.Single(instructions,
            i => i.Operation is X64Operation.CountBytes or X64Operation.SumWords or X64Operation.FindByte);
        int next = instructions[Array.IndexOf(instructions, op) + 1].Offset;
        return (op.Offset, next - op.Offset);
    }

    [Theory]
    [InlineData("sum", false)]
    [InlineData("sum", true)]
    [InlineData("count", false)]
    [InlineData("search", false)]
    public void RejectsPartialGroupsAndSingleBitEdits(string kind, bool signed)
    {
        (string method, X64Operation operation) = kind switch
        {
            "search" => (Search, X64Operation.FindByte),
            "count" => (Count, X64Operation.CountBytes),
            _ => (signed ? Sum.Replace("uint", "int") : Sum, X64Operation.SumWords)
        };
        byte[] code = Code(method);
        (int start, int length) = Group(code);
        byte[] group = code.AsSpan(start, length).ToArray();
        var reduction = Assert.Single(X64Instruction.Decode(group));
        Assert.Equal(operation, reduction.Operation);
        Assert.Equal(signed, reduction.Signed);

        // The initial three-byte MOV is also an admitted scalar instruction.
        for (int i = 4; i < length; i++)
        {
            Assert.Throws<InvalidDataException>(() => X64Instruction.Decode(group.AsSpan(0, i)));
        }

        for (int i = 0; i < length; i++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                group[i] ^= (byte)(1 << bit);
                Assert.Throws<InvalidDataException>(() => X64Instruction.Decode(group));
                group[i] ^= (byte)(1 << bit);
            }
        }

        // Redirect the short-input branch into every interior byte.
        Assert.Equal(0x82, code[start - 5]);
        for (int i = 1; i < length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(start - 4), i);
            Assert.Throws<InvalidDataException>(() => X64Instruction.Decode(code, allowLoop: true));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(255)]
    public void DecodesEveryBitOfTheCountLiteral(int marker)
    {
        byte[] code = Code(Count.Replace("10", marker.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        (int start, int length) = Group(code);
        var op = Assert.Single(X64Instruction.Decode(code.AsSpan(start, length)));
        Assert.Equal((ulong)marker * 0x01010101, op.Constant);
    }

    [Theory]
    [InlineData("count", "0A0A0A0A", "0B0B0B0B")] // Count a different event.
    [InlineData("sum", "B91000000039C8", "B90F00000039C8")] // Allow a short final block.
    [InlineData("sum", "B91000000001C8", "B90F00000001C8")] // Reprocess the last word.
    [InlineData("sum", "4801C84989C2", "4829C84989C2")] // Reverse the sign of the contribution.
    [InlineData("search", "B94000000039C8", "B93F00000039C8")] // Read a short block.
    [InlineData("search", "39C80F8409", "39C80F8509")] // Skip a block containing a match.
    [InlineData("search", "4489C901C8C3", "4489C929C8C3")] // Subtract the matched offset.
    [InlineData("search", "B94000000001C8", "B94100000001C8")] // Skip 65 bytes.
    public void AValidInstructionStreamMustStillMatchTheSource(string kind, string oldBytes, string newBytes)
    {
        string method = kind switch { "count" => Count, "search" => Search, _ => Sum };
        byte[] code = Code(method);
        int at = code.AsSpan().IndexOf(Convert.FromHexString(oldBytes));
        Assert.True(at >= 0);
        WithVerifiedSource(Source(method), verifier =>
        {
            verifier.VerifyX64(ImmutableArray.Create(code));
            Convert.FromHexString(newBytes).CopyTo(code, at);
            var failure = Assert.Throws<VerificationFailure>(() => verifier.VerifyX64(ImmutableArray.Create(code)));
            Assert.Equal("ZPH5002", failure.Code);
        });
    }
}
