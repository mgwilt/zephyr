using System;
using System.Globalization;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class CheckedArithmeticTests : VerificationTest
{
    [Theory]
    [InlineData("int", "x + 1", "2147483647")]
    [InlineData("int", "x - 1", "-2147483648")]
    [InlineData("uint", "x - 1", "0")]
    [InlineData("uint", "x + 1", "4294967295")]
    [InlineData("long", "-x", "-9223372036854775808")]
    [InlineData("ulong", "x + 1", "18446744073709551615")]
    public void ReportsARealWitnessForScalarOverflow(string type, string expression, string witness)
    {
        var diagnostic = Fail("ZPH2003",
            $"static verified {type} F({type} x) => checked({expression});", dialect: true);
        Assert.Equal(witness, diagnostic.Counterexample!["x"]);
    }

    [Fact]
    public void WidenedCheckedValueIsOnlyValidOnThePathThatProvedIt()
    {
        var error = Fail("ZPH2001", """
            static verified long Next(int x)
                ensures result == (long)x + 1;
            {
                if (x < int.MaxValue)
                    return checked(x + 1);
                return unchecked(x + 1);
            }
            """, dialect: true);
        Assert.Equal(int.MaxValue.ToString(CultureInfo.InvariantCulture), error.Counterexample!["x"]);
        Assert.Equal(int.MinValue.ToString(CultureInfo.InvariantCulture), error.Counterexample["$result"]);
    }

    [Fact]
    public void RequiresProofOfEveryIntermediateEvenIfAChainCancels()
    {
        Fail("ZPH2003", """
            static verified long Original(int x)
                ensures result == x;
                => checked(x + 1 - 1);
            """, dialect: true);
    }

    [Fact]
    public void PreservesSignedAndUnsignedProductsAcrossWidening()
    {
        Pass("""
            static verified long Signed(short x, short y)
                ensures result == (long)x * y;
                => checked(x * y);
            static verified ulong Unsigned(ushort x, ushort y)
                ensures result == (ulong)x * y;
                => checked((uint)x * y);
            """, dialect: true, new VerificationOptions { CheckIntermediateLanguage = true });
    }

    [Fact]
    public void CILUsesOnlyCompatibleCheckedIntermediates()
    {
        Pass("""
            static verified ulong Counters(uint a, uint b, uint c, uint d, uint e, uint f, uint g, uint h)
                ensures result <= 8UL * uint.MaxValue;
            {
                ulong first = checked((ulong)a + b + c + d);
                return checked(first + e + f + g + h);
            }
            static verified uint Reinterpret(int x)
                requires x < -1;
                => checked(unchecked((uint)checked(x + 1)) - 1);
            static verified int Signed(uint x)
                requires x > 2147483648U && x < uint.MaxValue;
                => checked(unchecked((int)checked(x + 1)) + 1);
            """, dialect: true, new VerificationOptions { CheckIntermediateLanguage = true });
    }

    [Fact]
    public void RetainsTheGeneralSolverForArrayReads()
    {
        var error = Fail("ZPH2003", """
            static verified int Inc(int[] items)
                requires items != null && items.Length > 0;
                => checked(items[0] + 1);
            """, dialect: true);
        Assert.Equal("2147483647", error.Counterexample!["items[0]"]);
    }
}
