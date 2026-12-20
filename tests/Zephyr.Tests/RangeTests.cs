namespace Zephyr.Tests;

public sealed class RangeTests : VerificationTest
{
    [Theory]
    [InlineData("xs[^0]")]
    [InlineData("xs[^distance]")]
    [InlineData("xs[1..0].Length")]
    [InlineData("xs[^1..^2].Length")]
    [InlineData("xs[..distance].Length")]
    [InlineData("xs[distance..].Length")]
    public void RejectsInvalidOffsets(string access) =>
        Fail("ZPH2005", $"static verified int F(ReadOnlySpan<int> xs, int distance) requires xs.Length >= 2; => {access};", dialect: true);

    [Fact]
    public void VerifiesInteriorRanges() =>
        Pass("""
            [NoAlloc] static verified int F(ReadOnlySpan<int> xs)
                requires xs.Length >= 3;
                ensures result == xs[xs.Length - 2];
                => xs[1..^1][^1];
            """, dialect: true);

    [Fact]
    public void RejectsAStoreOutsideTheDeclaredSlice() =>
        Fail("ZPH2011", """
            static verified void Write(Span<int> xs)
                requires xs.Length > 1;
                modifies xs[1..];
            {
                xs[0] = 9;
            }
            """, dialect: true);

    [Fact]
    public void ChecksPermissionsAtTheCallSite() =>
        Fail("ZPH2011", """
            static verified void Write(Span<int> xs)
                requires xs.Length > 1;
                modifies xs[1..];
            {
                xs[1] = 9;
            }
            static verified void Caller(Span<int> xs)
                requires xs.Length > 1;
                modifies xs[..1];
            {
                Write(xs);
            }
            """, dialect: true);

    [Fact]
    public void ArrayRangesCopyByValue() =>
        Pass("""
            static verified int F(int[] xs)
                requires xs != null && xs.Length >= 3;
                ensures result == old(xs[1]);
                ensures xs[1] == old(xs[1]);
            {
                int[] data = xs[1..^1];
                int first = data[0];
                data[0] = 42;
                return first;
            }
            """, dialect: true);

    [Fact]
    public void ArrayRangeIsAnAllocation() =>
        Fail("ZPH2007", """
            [NoAlloc] static verified int F(int[] xs)
                requires xs != null && xs.Length >= 1;
                => xs[..1][^1];
            """, dialect: true);

    [Fact]
    public void ArrayFromEndIndexDoesNotAllocate() =>
        Pass("""
            [NoAlloc] static verified int F(int[] xs)
                requires xs != null && xs.Length >= 1;
                ensures result == xs[xs.Length - 1];
                => xs[^1];
            """, dialect: true);
}
