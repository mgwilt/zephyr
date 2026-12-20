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
