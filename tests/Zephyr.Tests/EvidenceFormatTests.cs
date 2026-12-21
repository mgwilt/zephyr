using System;
using Zephyr.ProofChecking;

namespace Zephyr.Tests;

public sealed class EvidenceFormatTests
{
    [Fact]
    public void AcceptsOnlySixtyFourLowercaseHexDigits()
    {
        char[] text = new char[129];
        Array.Fill(text, 'b');
        for (int length = 0; length <= text.Length; length++)
        {
            Assert.Equal(length == 64, EvidenceFormat.IsDigest(text.AsSpan(0, length)));
        }

        Span<char> digest = text.AsSpan(0, 64);
        for (int code = 0; code <= char.MaxValue; code++)
        {
            digest[^1] = (char)code;
            Assert.Equal("0123456789abcdef".Contains((char)code), EvidenceFormat.IsDigest(digest));
        }

        digest[^1] = '0';
        for (int i = 0; i < digest.Length; i++)
        {
            digest[i] = 'A';
            Assert.False(EvidenceFormat.IsDigest(digest));
            digest[i] = 'f';
            Assert.True(EvidenceFormat.IsDigest(digest));
        }
    }
}
