namespace Zephyr.Tests;

public sealed class ArrayIdentityTests : VerificationTest
{
    [Fact]
    public void NullSurvivesAssignmentsArgumentsAndPatterns()
    {
        Pass("""
            [Verified] static int Length(int[]? values)
            {
                Ensures(Result<int>() == (values == null ? 0 : values.Length));
                return values is null ? 0 : values.Length;
            }
            [Verified] static int Missing()
            {
                Ensures(Result<int>() == 0);
                int[]? empty = null;
                Assert(empty is null);
                return Length(empty) + Length(null);
            }
            """);
    }

    [Fact]
    public void RejectsNullDereferenceAndNullAtAnObligatoryCall()
    {
        Fail("ZPH2006", "[Verified] static int F() { int[]? x = null; return x!.Length; }");
        Fail("ZPH2002", """
            [Verified] static int Read(int[] x) { Requires(x != null); return x.Length; }
            [Verified] static int F() => Read(null!);
            """);
    }

    [Fact]
    public void InequalityProvesSeparationForArrays()
    {
        Pass("""
            [Verified]
            static void ClearFirst(int[] a, int[] b)
            {
                Requires(a != null && b != null && a.Length > 0 && b.Length > 0);
                Requires(a != b);
                Modifies(a);
                Ensures(b[0] == Old(b[0]));
                a[0] = 0;
            }
            """);
    }

    [Fact]
    public void EqualReferencesSeeTheSameMutations()
    {
        Pass("""
            [Verified]
            static int ClearFirst(int[] a, int[] b)
            {
                Requires(a != null && a.Length > 0 && a == b);
                Modifies(a);
                Ensures(Result<int>() == 0);
                a[0] = 0;
                return b[0];
            }
            """);
    }

    [Fact]
    public void EqualLengthDoesNotEstablishIdentityEvenForEmptyArrays()
    {
        Fail("ZPH2008", """
            [Verified] static void F(int[] a, int[] b)
            {
                Requires(a != null && b != null && a.Length == 0 && b.Length == 0);
                Assert(a == b);
            }
            """);
        Pass("[Verified] static void F() { var a = new int[0]; var b = new int[0]; Assert(a != b); }");
    }

    [Fact]
    public void EmptyRangeCopiesMayShareAnIdentity()
    {
        Fail("ZPH2008", """
            [Verified] static void F(int[] a)
            {
                Requires(a != null);
                var b = a[..0];
                var c = a[..0];
                Assert(b != c);
            }
            """);
    }
}
