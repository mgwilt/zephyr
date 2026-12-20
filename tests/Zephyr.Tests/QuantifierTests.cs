using System;
using System.Linq;
using Microsoft.Z3;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class QuantifierTests : VerificationTest
{
    [Fact]
    public void AReadAtASavedIndexCanDisproveTheUniversalAfterTheLoop()
    {
        const string Search = """
            static verified int Find(ReadOnlySpan<byte> values)
                ensures (result == -1) == ForAll(values, value => value != 0);
            {
                int saved = -1;
                for (int i = 0; i < values.Length; i++)
                {
                    invariant saved >= -1 && saved < i;
                    invariant saved < 0 || values[saved] == 0;
                    invariant saved >= 0 || ForAll(values[..i], value => value != 0);
                    if (values[i] == 0)
                    {
                        saved = i;
                    }
                }

                return saved;
            }
            """;
        VerificationResult verified = Pass(Search, true, new() { IncludeQueries = true, CheckIntermediateLanguage = true });
        var obligations = verified.Methods.Single().Obligations;
        // The final invariant is guarded by saved >= 0. Instantiate it
        // both at entry and on each branch through the loop body.
        var invariants = obligations.Where(o => o.Kind == "ZPH2009").GroupBy(o => o.Location.Line);
        var guarded = invariants.MaxBy(group => group.Key)!;
        Assert.Equal(3, guarded.Count());
        Assert.All(guarded, o => Assert.DoesNotContain("(forall", o.Query));
        var returns = obligations.Where(o => o.Kind == "ZPH2001").ToArray();
        Assert.NotEmpty(returns);
        Assert.All(returns, o => Assert.DoesNotContain("(forall", o.Query));
        Fail("ZPH2001", Search.Replace("return saved;", "return -1;"), true);
    }

    [Fact]
    public void ExtendedPrefixEncodingMatchesSignedInt32ComparisonEvenOnWraparound()
    {
        var input = ZephyrCompilation.Create([SourceDocument.Parse("test.cs", "class Subject { }")]);
        using var prover = new Prover(input, new VerificationOptions(), default);
        Context z = prover.Context;
        BitVecExpr current = z.MkBVConst("current", 32);
        BitVecExpr index = z.MkBVConst("index", 32);
        BitVecExpr end = z.MkBVAdd(current, z.MkBV(1, 32));
        prover.TrackLoopIndex(current);
        BoolExpr comparison = prover.BeforeEnd(index, end);
        Assert.True(comparison.IsAnd);
        using Solver solver = z.MkSolver();
        solver.Assert(z.MkXor(comparison, z.MkBVSLT(index, end)));
        Assert.Equal(Status.UNSATISFIABLE, solver.Check());
    }

    [Fact]
    public void DistinctUniversalsCanNeedDifferentCounterexampleIndices()
    {
        // No single element can be both 0 and 1. On a mixed buffer the
        // disjunction of the two universals is nevertheless false.
        VerificationDiagnostic error = Fail("ZPH2001", """
            static verified void Check(ReadOnlySpan<int> values)
                requires values.Length == 2 && values[0] == 0 && values[1] == 1;
                ensures ForAll(values, i => i != 0) || ForAll(values, i => i != 1);
            { }
            """, dialect: true);
        Assert.NotNull(error.Counterexample);
    }

    [Fact]
    public void NestedRangeBindersKeepTheirOwnIndices()
    {
        const string code = """
            static verified void Check()
                ensures ForAll(0, 2, i => Exists(0, 2, j => i != j));
            { }
            """;
        Pass(code, dialect: true);
        Fail("ZPH2001", code.Replace("Exists(0, 2, j => i != j)", "ForAll(0, 2, j => i == j)"), dialect: true);
    }

    [Fact]
    public void NestedNegativePredicatesPreserveLogicalPolarity()
    {
        const string rule = """
            static verified void Check(ReadOnlySpan<int> values)
                requires values.Length == 2 && values[0] == 0 && values[1] == 1;
                ensures !ForAll(values, i => i != 0) && !ForAll(values, i => i != 1);
            { }
            """;
        Pass(rule, dialect: true);
        Fail("ZPH2001", rule.Replace("values[0] == 0", "values[0] == 1"), dialect: true);
    }

    [Fact]
    public void RelatesOneUniversalToAConjunctionWithTwoIndependentPredicates()
    {
        const string rule = """
            static verified void Check(ReadOnlySpan<int> values)
                ensures ForAll(values, i => i >= 0 && i <= 10) ==
                    (ForAll(values, i => i >= 0) && ForAll(values, i => i <= 10));
            { }
            """;
        VerificationResult result = Pass(rule, dialect: true, new VerificationOptions { IncludeQueries = true });
        ProofObligation check = Assert.Single(result.Methods[0].Obligations, o => o.Kind == "ZPH2001");
        Assert.Contains("proof.predicate", check.Query);
        Assert.DoesNotContain("forall", check.Query);
        Fail("ZPH2001", rule.Replace("i >= 0 && i <= 10", "i > 0 && i <= 10"), dialect: true);
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void TranslationPreservesTheSharedInvariantAtLoopCuts(NativeTarget target)
    {
        var result = Pass("""
            [Total, NoAlloc]
            static verified void Clear(Span<byte> values)
                modifies values;
                ensures AllEqual(values, (byte)0);
            {
                for (int i = 0; i < values.Length; i++)
                {
                    values[i] = 0;
                }
            }
            """, dialect: true, new() { NativeTarget = target, IncludeQueries = true });
        var checks = result.Methods.Single().Obligations.Where(o => o.Kind is "ZPH4002" or "ZPH5002");
        Assert.Contains(checks, o => o.Query!.Contains("forall", StringComparison.Ordinal));
        Assert.All(checks, o => Assert.DoesNotContain("proof.predicate.", o.Query));
    }

    [Theory]
    [InlineData("key == values[i]")]
    [InlineData("values[i] == key")]
    public void InfersPromotedByteComparisonAndChecksTheMachineLoop(string comparison)
    {
        string code = $$"""
            [Total, Pure, NoAlloc]
            static verified int Find(ReadOnlySpan<byte> values, byte key)
                ensures result == -1 || result >= 0 && result < values.Length && values[result] == key;
                ensures ForAll(values[..(result < 0 ? values.Length : result)], b => b != key);
            {
                for (int i = 0; i < values.Length; i++)
                {
                    if ({{comparison}}) return i;
                }
                return -1;
            }
            """;
        VerificationResult result = Pass(code, dialect: true, new VerificationOptions { NativeTarget = NativeTarget.LinuxArm64 });
        Assert.Contains(result.Methods.Single().Obligations,
            obligation => obligation.Description.Contains("absence of earlier matches", StringComparison.Ordinal));
        Fail("ZPH2001", code.Replace("return i;", "return -1;"), dialect: true);
    }

    [Fact]
    public void EmptyViewDoesNotEvaluateThePredicateAtAPhantomIndex()
    {
        Pass("""
            static verified void Empty(Span<int> data)
                ensures ForAll(data[..0], (index, value) => 1 / value > index);
            { }
            """, dialect: true);
    }

    [Fact]
    public void SliceIndicesStartAtZeroAndAreRelativeToTheView()
    {
        const string code = """
            [Verified] static void ClearSecond(Span<int> data)
            {
                Requires(data.Length >= 2);
                Modifies(data.Slice(1, 1));
                Ensures(ForAll(data.Slice(1), (i, value) => i != 0 || value == 0));
                data[1] = 0;
            }
            """;
        Pass(code);
        Fail("ZPH2001", code.Replace("i != 0", "i != 1"));
    }

    [Fact]
    public void ComparesEntryAndExitAtTheSamePosition()
    {
        const string code = """
            static verified void SetFirst(Span<byte> data, byte initial)
                requires data.Length > 0;
                modifies data[..1];
                ensures ForAll(data, old(data), (i, after, before) => after == (i == 0 ? initial : before));
            { data[0] = initial; }
            """;
        Pass(code, dialect: true);
        Fail("ZPH2001", code.Replace("initial : before", "before : initial"), dialect: true);
    }

    [Fact]
    public void ComparesTwoElementTypesAndRequiresEqualExtents()
    {
        const string code = """
            static verified void Extend(ReadOnlySpan<short> source, Span<int> target)
                requires source.Length == 1 && target.Length == 1;
                modifies target;
                ensures ForAll(source, target, (left, right) => left == right);
            { target[0] = source[0]; }
            """;
        Pass(code, dialect: true);
        Fail("ZPH2001", code.Replace("target.Length == 1", "target.Length >= 1"), dialect: true);
        Fail("ZPH2001", code.Replace("= source[0]", "= (ushort)source[0]"), dialect: true);
    }

    [Fact]
    public void ReportsTheViolatingPairOutsideTheInputPreview()
    {
        var error = Fail("ZPH2001", """
            static verified void Change(Span<short> values)
                requires values.Length == 12 && values[11] == 42;
                modifies values;
                ensures ForAll(old(values), values, (before, after) => before == after);
            { values[11] = -1; }
            """, dialect: true);
        var witness = error.Counterexample!;
        Assert.Equal("11", witness["$index"]);
        Assert.Equal("42", witness["$left"]);
        Assert.Equal("-1", witness["$right"]);
    }

    [Fact]
    public void ReportsTheIndexRelativeToTheSlice()
    {
        var error = Fail("ZPH2001", """
            static verified void Constant(Span<int> values)
                requires values.Length == 2 && values[1] == -42;
                ensures ForAll(values[1..], value => value > 0);
            { }
            """, dialect: true);
        Assert.Equal("0", error.Counterexample!["$index"]);
        Assert.Equal("-42", error.Counterexample["$value"]);
    }

    [Fact]
    public void RequiresAllPossibleElementEvaluationsToBeSafe()
    {
        Fail("ZPH2004", """
            static verified void Divide(Span<int> values)
                ensures ForAll(values, item => 10 / item == 0);
            { }
            """, dialect: true);
    }

    [Fact]
    public void RejectsLambdasWithStatements()
    {
        Fail("ZPH1002", """
            static verified void Unsupported(Span<int> data)
                ensures ForAll(data, value => { int x = value; return x == value; });
            { }
            """, dialect: true);
    }
}
