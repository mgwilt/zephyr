using System.Linq;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class PairQuantifierTests : VerificationTest
{
    private static readonly VerificationOptions s_cil = new() { CheckIntermediateLanguage = true };

    [Fact]
    public void PairsAreIndependentOfTheViewLengthsAndUseRelativeIndices()
    {
        const string Rule = """
            static verified void Compare(ReadOnlySpan<byte> ids, ReadOnlySpan<int> costs)
                requires ids.Length == 3 && costs.Length == 2;
                requires ids[1] == 5 && ids[2] == 6 && costs[1] == -10;
                ensures ForAllPairs(ids[1..], costs[1..], (i, id, j, cost) => id == 5 + i && cost == -10 && j == 0);
            { }
            """;
        Pass(Rule, dialect: true, s_cil);
        VerificationDiagnostic mismatch = Fail("ZPH2001", Rule.Replace("id == 5 + i", "id == 5"), dialect: true);
        Assert.Equal("1", mismatch.Counterexample!["$leftIndex"]);
        Assert.Equal("0", mismatch.Counterexample["$rightIndex"]);
        Assert.Equal("6", mismatch.Counterexample["$left"]);
        Assert.Equal("-10", mismatch.Counterexample["$right"]);
    }

    [Fact]
    public void CoversMismatchesOffTheDiagonal()
    {
        VerificationDiagnostic error = Fail("ZPH2001", """
            static verified void Distinct(ReadOnlySpan<byte> ids)
                requires ids.Length == 2 && ids[0] != ids[1];
                ensures ForAllPairs(ids, ids, (x, y) => x == y);
            { }
            """, dialect: true);
        Assert.NotEqual(error.Counterexample!["$leftIndex"], error.Counterexample["$rightIndex"]);
        Assert.NotEqual(error.Counterexample["$left"], error.Counterexample["$right"]);
    }

    [Fact]
    public void MultipleFalsePredicatesCanHaveDifferentWitnesses()
    {
        const string Body = """
            static verified void Verify(ReadOnlySpan<byte> values)
                requires values.Length == 2;
                ensures ForAllPairs(values, values, (i, x, j, y) => i <= j)
                    || ForAllPairs(values, values, (i, x, j, y) => i >= j);
            { }
            """;
        Fail("ZPH2001", Body, dialect: true);
        Pass(Body.Replace("== 2", "== 1"), dialect: true);
    }

    [Fact]
    public void EitherEmptyViewIsVacuousIncludingThePredicatesSafetyChecks() =>
        Pass("""
            static verified void Empty(ReadOnlySpan<int> values)
                ensures ForAllPairs(values, values[..0], (x, y) => 1 / y == x);
                ensures ForAllPairs(values[..0], values, (x, y) => 1 / x == y);
            { }
            """, dialect: true, s_cil);

    [Fact]
    public void PredicateSafetyRequiresBothActualCoordinates() =>
        Fail("ZPH2004", """
            static verified void Check(ReadOnlySpan<int> values)
                requires values.Length == 2 && values[0] == 1 && values[1] == 0;
                ensures ForAllPairs(values, values, (i, x, j, y) => i != 0 || j != 1 || x / y == 1);
            { }
            """, dialect: true);

    [Fact]
    public void RelatesAStoredValueToTheCompleteSnapshot()
    {
        const string Code = """
            static verified void Set(Span<byte> data)
                requires data.Length >= 1;
                requires AllEqual(data, (byte)0);
                modifies data[..1];
                ensures ForAllPairs(old(data), data[..1], (original, stored) => original < stored);
            {
                data[0] = 1;
            }
            """;
        Pass(Code, dialect: true, s_cil);
        Fail("ZPH2001", Code.Replace("data[0] = 1", "data[0] = 0"), dialect: true);
    }

    [Fact]
    public void PreservesAnIndependentFailureInAMixedFormula()
    {
        const string Rule = """
            static verified void Compare(ReadOnlySpan<byte> values)
                requires values.Length == 2 && values[0] == 0 && values[1] == 1;
                ensures ForAll(values, x => x > 0) || ForAllPairs(values, values, (x, y) => x <= y);
            { }
            """;
        Fail("ZPH2001", Rule, dialect: true);
        var proof = Pass(Rule.Replace(" || ", " == "), dialect: true, new VerificationOptions { IncludeQueries = true });
        Assert.Contains("proof.partner", proof.Methods[0].Obligations.Single(o => o.Kind == "ZPH2001").Query);
    }

    [Fact]
    public void DoesNotAssumeAnEmptyViewHasAnElement() =>
        Fail("ZPH2001", """
            static verified void Empty(ReadOnlySpan<int> values)
                requires values.Length == 0;
                ensures !ForAllPairs(values, values, (x, y) => false);
            { }
            """, dialect: true);

    [Fact]
    public void NoRuntimeAllocationOrLambdaRemainsInTheCaller()
    {
        const string Body = """
            [Verified, Total, Pure, NoAlloc]
            static int Get(ReadOnlySpan<byte> ids)
            {
                Ensures(ForAllPairs(ids, ids, (x, y) => x <= 255 && y <= 255));
                return ids.Length;
            }
            """;
        VerificationResult result = Pass(Body, options: s_cil);
        VerificationResult ordinary = Pass(Body.Replace("Ensures(ForAllPairs(ids, ids, (x, y) => x <= 255 && y <= 255));", ""),
            options: s_cil);
        Assert.Equal(ordinary.Methods[0].CilSha256, result.Methods[0].CilSha256);
    }
}
