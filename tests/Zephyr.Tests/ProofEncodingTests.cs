using System;
using System.Buffers.Binary;
using System.Text.Json;
using System.Threading;
using Zephyr.ProofChecking;

namespace Zephyr.Tests;

public sealed class ProofEncodingTests
{
    [Theory]
    [InlineData("00", 0u)]
    [InlineData("01", 1u)]
    [InlineData("7F", 127u)]
    [InlineData("8001", 128u)]
    [InlineData("FF7F", 16383u)]
    [InlineData("808001", 16384u)]
    [InlineData("FFFFFF7F", 268435455u)]
    [InlineData("8080808001", 268435456u)]
    [InlineData("FFFFFFFF0F", uint.MaxValue)]
    public void ReadsExactlyOneShortestUnsignedInteger(string hex, uint expected)
    {
        byte[] wire = Convert.FromHexString(hex);
        (uint value, int length) = ProofEncoding.Read([.. wire, 0x99]);
        Assert.Equal(expected, value);
        Assert.Equal(wire.Length, length);
        for (int i = 0; i < length; i++)
        {
            Assert.Equal((0u, 0), ProofEncoding.Read(wire.AsSpan(0, i)));
            Assert.Equal(wire[i], ProofEncoding.FirstByte(value));
            value >>= 7;
        }

        Assert.Equal(0u, value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("80")]
    [InlineData("8000")]
    [InlineData("8100")]
    [InlineData("FF8000")]
    [InlineData("FFFFFF00")]
    [InlineData("8080808000")]
    [InlineData("FFFFFFFF10")]
    [InlineData("FFFFFFFFFF01")]
    public void RejectsIncompleteOverlongAndOverflowingIntegers(string hex) =>
        Assert.Equal((0u, 0), ProofEncoding.Read(Convert.FromHexString(hex)));

    [Fact]
    public void ClassifiesEveryTwoBytePrefix()
    {
        Span<byte> wire = stackalloc byte[2];
        for (int bits = 0; bits <= ushort.MaxValue; bits++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(wire, (ushort)bits);
            int low = bits % 256;
            int high = bits / 256;
            (uint, int) expected = low < 128 ? ((uint)low, 1) :
                high is > 0 and < 128 ? ((uint)(128 * high + low - 128), 2) : (0u, 0);
            Assert.Equal(expected, ProofEncoding.Read(wire));
        }
    }

    [Fact]
    public void RoundTripsDeltasAtBothSignedBoundaries()
    {
        int[] values = [int.MinValue, int.MinValue + 1, -65536, -1, 0, 1, 65536, int.MaxValue - 1, int.MaxValue];
        foreach (int previous in values)
        {
            foreach (int value in values)
            {
                uint delta = ProofEncoding.EncodeDelta(previous, value);
                Assert.Equal(value, ProofEncoding.DecodeDelta(previous, delta));
            }
        }

        Assert.Equal(0u, ProofEncoding.EncodeDelta(1, 1));
        Assert.Equal(1u, ProofEncoding.EncodeDelta(2, 1));
        Assert.Equal(2u, ProofEncoding.EncodeDelta(1, 2));
        Assert.Equal(uint.MaxValue, ProofEncoding.EncodeDelta(0, int.MinValue));
    }

    [Fact]
    public void BothFormatsPreserveWitnessesAndEveryOrderedHint()
    {
        int[][] lines = [[-3, 0, 5], [int.MinValue, int.MaxValue, 0, 8, 7], [0, 2, 3]];
        foreach (string format in new[] { Certificate.Format, Certificate.PackedFormat })
        {
            var original = new Certificate(format, "digest", [new("0110", null), new(null, lines)]);
            byte[] bytes = original.Serialize();
            Certificate parsed = Certificate.Parse(bytes);
            Assert.Equal(format, parsed.Schema);
            Assert.Equal(original.EvidenceSha256, parsed.EvidenceSha256);
            Assert.Equal(original.Proofs[0], parsed.Proofs[0]);
            Assert.Null(parsed.Proofs[1].Assignment);
            Assert.Equal(lines.Length, parsed.Proofs[1].Steps!.Length);
            for (int i = 0; i < lines.Length; i++)
            {
                Assert.Equal(lines[i], parsed.Proofs[1].Steps![i]);
            }

            Assert.Equal(bytes, parsed.Serialize());
            var cancelled = new CancellationToken(canceled: true);
            Assert.Throws<OperationCanceledException>(() => parsed.Serialize(cancelled));
            Assert.Throws<OperationCanceledException>(() => Certificate.Parse(bytes, cancelled));
        }
    }

    [Theory]
    [InlineData("00")] // Empty line.
    [InlineData("0100")] // No room for both separator and hint.
    [InlineData("030002")] // Count exceeds remaining bytes.
    [InlineData("FFFFFFFF0F00")] // Oversized count before allocation.
    [InlineData("82000004")] // Overlong count.
    [InlineData("02008000")] // Overlong delta.
    [InlineData("020080")] // Truncated delta.
    [InlineData("02000480")] // Incomplete trailing line.
    public void RejectsMalformedPackedLinesBeforeResolution(string hex) =>
        Assert.Throws<CertificateException>(() => Certificate.Parse(Wire(hex)));

    [Fact]
    public void AcceptsReorderedFieldsAndResetsDeltasAtEachLine()
    {
        Certificate decoded = Certificate.Parse(Wire("0304030403000801"));
        int[][] lines = Assert.Single(decoded.Proofs).Steps!;
        Assert.Equal([2, 0, 2], lines[0]);
        Assert.Equal([0, 4, 3], lines[1]);
    }

    [Fact]
    public void BothVersionsRejectDuplicateOrUnknownPropertiesAndMalformedData()
    {
        Assert.Throws<JsonException>(() => Certificate.Parse("""
            {"schema":"zephyr.rup/v2","evidenceSha256":"digest","proofs":[],"schema":"zephyr.rup/v1"}
            """u8));
        Assert.Throws<JsonException>(() => Certificate.Parse("""
            {"schema":"zephyr.rup/v2","evidenceSha256":"digest","proofs":[],"ignored":true}
            """u8));
        Assert.Throws<JsonException>(() => Certificate.Parse("""
            {"schema":"zephyr.rup/v2","evidenceSha256":"digest","proofs":[{"assignment":null,"steps":"?"}]}
            """u8));
        Assert.Throws<CertificateException>(() => Certificate.Parse("""
            {"schema":"zephyr.rup/v2","evidenceSha256":"digest","proofs":[null]}
            """u8));
    }

    private static byte[] Wire(string hex) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        proofs = new[] { new { assignment = (string?)null, steps = Convert.FromHexString(hex) } },
        evidenceSha256 = "digest",
        schema = Certificate.PackedFormat
    });
}
