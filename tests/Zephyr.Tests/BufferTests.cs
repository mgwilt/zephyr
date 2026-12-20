using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class BufferTests : VerificationTest
{
    [Fact]
    public void ProvesIndexFromRequirements()
    {
        Pass("""
            static verified byte Read(scoped ReadOnlySpan<byte> data, int index)
                requires index >= 0 && index < data.Length;
                ensures result == data[index];
            {
                return data[index];
            }
            """, dialect: true);
    }

    [Fact]
    public void FindsOffByOne()
    {
        var error = Fail("ZPH2005", """
            static verified byte Read(ReadOnlySpan<byte> data, int index)
                requires index >= 0 && index <= data.Length;
                => data[index];
            """, dialect: true);
        Assert.Equal(error.Counterexample!["index"], error.Counterexample["data.Length"]);
    }

    [Fact]
    public void RejectsUndeclaredWrite() =>
        Fail("ZPH2011", """
            [Verified] static void Set(Span<int> values)
            {
                Requires(values.Length > 0);
                values[0] = 1;
            }
            """);

    [Fact]
    public void SlicedPrefixMatchesElementReadsInsideTheLoop()
    {
        Pass("""
            [Total, Pure]
            static verified bool Matches(ReadOnlySpan<byte> frame, ReadOnlySpan<byte> expected)
                requires frame.Length >= 16 && expected.Length <= frame.Length - 16;
                ensures result == PrefixEquals(frame[16..], expected);
            {
                for (int i = 0; i < expected.Length; i++)
                {
                    invariant PrefixEquals(frame[16..], expected[..i]);
                    if (frame[16 + i] != expected[i]) return false;
                }
                return true;
            }
            """, dialect: true, new VerificationOptions { CheckIntermediateLanguage = true });
    }

    [Fact]
    public void PrefixCannotExtendPastAnEmptySlice()
    {
        Pass("""
            static verified void Check(Span<byte> data)
                requires data.Length > 0;
                modifies data;
                ensures !PrefixEquals(data[^0..], data);
            {
                assert !PrefixEquals(data[^0..], data);
                data.Fill(0);
            }
            """, dialect: true);
    }

    [Fact]
    public void VerifiesCopyAndFrame()
    {
        Pass("""
            [Verified, Total, NoAlloc, NoThrow]
            internal static void CopyPrefix(scoped ReadOnlySpan<byte> src, scoped Span<byte> dst)
            {
                Requires(src.Length <= dst.Length);
                Requires(Disjoint(src, dst));
                Modifies(dst);
                Ensures(PrefixEquals(dst, Old(src)));
                Ensures(UnchangedFrom(dst, src.Length));
                for (int i = 0; i < src.Length; i++)
                {
                    Invariant(PrefixEquals(dst, Old(src).Slice(0, i)));
                    Invariant(UnchangedFrom(dst, i));
                    dst[i] = src[i];
                }
            }
            """);
    }
}
