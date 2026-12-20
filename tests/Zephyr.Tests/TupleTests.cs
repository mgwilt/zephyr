using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class TupleTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    private static ZephyrCompilation Compile(string methods) => ZephyrCompilation.Create([
        SourceDocument.Parse("Policy.zcs", "public static class Policy { " + methods + " }")
    ]);

    [Fact]
    public void ContractConstrainsAllOutputsAndPropagatesThroughCalls()
    {
        VerificationResult result = Pass("""
            static model (bool Approved, int Charge) Rule((int Available, int Request) plan) =>
                plan.Request > 0 && plan.Request <= plan.Available ? (true, plan.Request) : default;

            [Total, Pure, NoAlloc]
            static verified (bool Approved, int Charge) Grant((int Available, int Request) plan)
                ensures result == Rule(plan);
                => Rule(plan);

            [Total, Pure, NoAlloc]
            static verified int Reserve(int available, int request)
                requires available >= 0;
                ensures result == available - Rule((available, request)).Charge;
                ensures result >= 0 && result <= available;
            {
                var (ok, cost) = Grant((available, request));
                return ok ? checked(available - cost) : available;
            }
            """, dialect: true, s_il);
        Assert.Equal(3, result.Methods.Length);
        Assert.All(result.Methods, m => Assert.NotNull(m.CilSha256));
        Assert.Contains("(bool Approved, int Charge)", result.Methods[1].Signature);
    }

    [Fact]
    public void AttributeSurfaceUsesTheSameSemantics() =>
        Pass("""
            [Verified, NoAlloc, Pure, Total]
            public static (int Count, bool Ready) Check(int input)
            {
                Ensures(Result<(int Count, bool Ready)>().Count == input);
                Ensures(Result<(int Count, bool Ready)>().Ready == (input != 0));
                return new ValueTuple<int, bool>(input, input != 0);
            }
            """, options: s_il);

    [Fact]
    public void CopiesAreIndependentAndParametersInPostconditionsReferToEntry()
    {
        Pass("""
            static verified (int First, int Second) Flip((int First, int Second) p)
                ensures result == (p.Second, p.First);
            {
                var copy = p;
                (copy.First, copy.Second) = (copy.Second, copy.First);
                assert p == old(p);
                p = copy;
                return p;
            }
            static verified int Updates(int x, int y)
                requires x < int.MaxValue;
                ensures result == x + 1;
            {
                var a = (First: x, Second: y);
                var b = a;
                b.First++;
                a.Second = b.First;
                assert a.First == x;
                return a.Item2;
            }
            """, dialect: true, s_il);
    }

    [Theory]
    [InlineData("static verified (int A, bool B) Blank() ensures result == (0, false); => default;")]
    [InlineData("static verified (int A, bool B) Blank() => new ValueTuple<int, bool>();")]
    [InlineData("static verified (int, uint) Widen((byte, char) p) => p;")]
    [InlineData("static verified (int, uint) Named(int x, uint y) => new ValueTuple<int, uint>(item2: y, item1: x);")]
    [InlineData("static verified bool Equal((byte, uint) p, (short, long) q) => p == q;")]
    [InlineData("static verified bool IsDifferent((int, int) p) ensures result == (p.Item1 != 0 || p.Item2 != 1); => p != (0, 1);")]
    [InlineData("static verified (long, int) Convert((short, byte) p) { (long x, int y) = p; return (x, y); }")]
    [InlineData("static verified int Ignore((int, int) p) { (int a, _) = p; return a; }")]
    [InlineData("static verified int Last((int, int) p) ensures result == p.Item2; { int x; (x, x) = p; return x; }")]
    [InlineData("static verified int Swap(int x, int y) ensures result == y; { (x, y) = (y, x); return x; }")]
    [InlineData("static verified (int A, int B) Add((int A, int B) p) { p.A++; p.B = p.A; return p; }")]
    [InlineData("static verified (sbyte A, ushort B) Add((sbyte A, ushort B) p) { p.A++; p.B--; return p; }")]
    [InlineData("static verified (long A, bool B) Update((long A, bool B) p) { p.A += 4L; p.B = !p.B; return p; }")]
    [InlineData("static verified (int, bool) Select(int n) => n switch { 1 => (2, false), 2 => (1, true), _ => default };")]
    [InlineData("static verified (bool, byte, sbyte, short, ushort, ulong, long) All(long x) => (true, 1, 2, 3, 4, 5, x);")]
    [InlineData("static verified bool Match((int A, byte B) p) => p is (> 5, 1) or { A: 0, B: 4 };")]
    [InlineData("static verified int Amount((bool Ok, int Cost) p) => p switch { (true, var cost) when cost > 0 => cost, _ => 0 };")]
    [InlineData("static verified int Match((bool, int) p) { if (p is (true, int cost)) return cost; return 0; }")]
    public void HandlesPrimitiveOperations(string source) => Pass(source, dialect: true, s_il);

    [Fact]
    public void NarrowingChecksEachField()
    {
        const string Method = "static verified (byte, int) Narrow((int A, long B) p)";
        const string Body = " => checked(((byte, int))p);";
        const string Bounds = "requires p.A >= 0 && p.A <= byte.MaxValue; requires p.B >= int.MinValue && p.B <= int.MaxValue;";
        Pass(Method + Bounds + Body, dialect: true, s_il);
        var error = Fail("ZPH2003", Method + " requires p.A == 0;" + Body, dialect: true);
        Assert.True(long.Parse(error.Counterexample!["p.B"], System.Globalization.CultureInfo.InvariantCulture)
            is < int.MinValue or > int.MaxValue);
    }

    [Theory]
    [InlineData("=> ((byte, int))p;", false, true)]
    [InlineData("=> ((byte, int))p;", true, false)]
    [InlineData("=> unchecked(((byte, int))p);", true, true)]
    [InlineData("=> checked(((byte, int))p);", false, false)]
    [InlineData("{ checked { return ((byte, int))p; } }", false, false)]
    [InlineData("{ checked { return unchecked(((byte, int))p); } }", true, true)]
    [InlineData("{ unchecked { return checked(((byte, int))p); } }", false, false)]
    public void ChecksAmbientAndLexicalOverflowContext(string body, bool checkOverflow, bool accepted)
    {
        var source = SourceDocument.Parse("Cast.zcs", "static class Policy { static verified (byte, int) " +
            "Narrow((int, int) p) " + body + " }");
        var compilation = ZephyrCompilation.Create([source], options: new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary, checkOverflow: checkOverflow, optimizationLevel: OptimizationLevel.Release));
        var verifier = new ZephyrVerifier();
        foreach (VerificationOptions options in new[] { new VerificationOptions(), s_il })
        {
            var result = verifier.Verify(compilation, options);
            Assert.Equal(accepted, result.Success);
            if (!accepted)
            {
                Assert.Equal("ZPH2003", Assert.Single(result.Diagnostics).Code);
            }
        }
    }

    [Fact]
    public void ComparesCompleteResultsWhenClausesAreWeak()
    {
        const string Before = """
            static verified (bool Approved, int Charge) Grant(int budget)
                requires budget >= 0;
                ensures result.Charge >= 0;
                => (budget > 0, budget);
            """;
        VerificationResult result = new ZephyrVerifier().Compare(Compile(Before),
            Compile(Before.Replace("0, budget", "0, 0")));
        VerificationDiagnostic failure = Assert.Single(result.Diagnostics);
        Assert.Equal("ZPH4002", failure.Code);
        Assert.Equal(failure.Counterexample!["budget"], failure.Counterexample["$source.Charge"]);
        Assert.NotEqual("0", failure.Counterexample["$source.Charge"]);
        Assert.Equal("0", failure.Counterexample["$cil.Charge"]);
        Assert.Equal("true", failure.Counterexample["$cil.Approved"]);
        Assert.Empty(result.VerifiedImage);
    }

    [Fact]
    public void DoesNotConflateCallOutputsWithIdenticalTypes()
    {
        const string Code = """
            static verified (int X, int Y) Copy((int X, int Y) p) => p;
            static verified int Incorrect(int x, int y)
                ensures result == 0;
            {
                var (left, right) = Copy((x, y));
                return left - right;
            }
            """;
        VerificationResult bad = Check(Code, dialect: true, s_il);
        Assert.Equal("ZPH2001", Assert.Single(bad.Diagnostics).Code);
        var verifier = new ZephyrVerifier();
        const string Weak = "static verified (int, int) Copy((int, int) p) => p; " +
            "static verified int F(int x, int y) => Copy((x, y)).Item1;";
        Assert.Equal("ZPH4002", Assert.Single(verifier.Compare(Compile(Weak),
            Compile(Weak.Replace("x, y", "y, x"))).Diagnostics).Code);
    }

    [Fact]
    public void RejectsFieldLayoutAndNameChanges()
    {
        var verifier = new ZephyrVerifier();
        const string Original = "static verified (int Charge, int Left) F() => (0, 1);";
        var changedType = verifier.Verify(Compile(Original.Replace("int Left", "long Left")), s_il);
        Assert.True(changedType.Success);
        var mismatch = verifier.VerifyImage(Compile(Original), changedType.VerifiedImage);
        Assert.Equal("ZPH4001", Assert.Single(mismatch.Diagnostics).Code);
        var renamed = verifier.Compare(Compile(Original), Compile(Original.Replace("Left", "Spent")));
        Assert.Equal("signature", Assert.Single(renamed.Diagnostics).ContractChange!.Kind);
    }

    [Fact]
    public void RefinementChecksPromisesAndModelEquivalenceIndependently()
    {
        var verifier = new ZephyrVerifier();
        const string Rule = "static model (bool Enabled, int Cost) F(int n) => (n > 0, n);";
        var change = verifier.Refine(Compile(Rule), Compile(Rule.Replace("0, n", "0, 1")));
        var issue = Assert.Single(change.Diagnostics);
        Assert.Equal("ZPH3004", issue.Code);
        Assert.NotEqual(issue.Counterexample!["$reviewed.Cost"], issue.Counterexample["$candidate.Cost"]);
        const string Method = "static verified (int Left, int Used) F(int n) ensures result == (n, 0); => (n, 0);";
        var weak = verifier.Refine(Compile(Method), Compile(Method.Replace("result == (n, 0)", "result.Left == n")));
        Assert.NotEqual("0", Assert.Single(weak.Diagnostics).Counterexample!["$allowedResult.Used"]);
    }

    [Fact]
    public void LoopsCompareEveryCarriedFieldAndForgetFieldWrites()
    {
        const string Loop = """
            [Total]
            static verified (int Used, int Free) Fill(int total)
                requires total >= 0;
                ensures result == (total, 0);
            {
                var pair = (Used: 0, Free: total);
                while (pair.Free > 0)
                {
                    invariant pair.Used >= 0 && pair.Free >= 0 && pair.Used <= total;
                    invariant pair.Free == total - pair.Used;
                    decreases pair.Free;
                    pair.Used++;
                    pair.Free--;
                }

                return pair;
            }
            """;
        Pass(Loop, dialect: true, s_il);
        Fail("ZPH2001", """
            static verified int F(int n) ensures result == 0;
            {
                var state = (Value: 0, Other: 0);
                for (int i = 0; i < n; i++) state.Value++;
                return state.Value;
            }
            """, dialect: true);
        Fail("ZPH2001", """
            static verified int F(int n) ensures result == 0;
            {
                int x = 0, y = 1;
                for (int i = 0; i < n; i++) (x, y) = (y, x);
                return x;
            }
            """, dialect: true);
    }

    [Theory]
    [InlineData("static verified (string, int) Unsupported() => (\"A\", 0);")]
    [InlineData("static verified ((int, int), int) Nested() => ((0, 0), 0);")]
    [InlineData("static verified (int, int, int, int, int, int, int, int) Long() => default;")]
    [InlineData("struct Op { } static verified (Op, int) WithStruct() => default;")]
    [InlineData("static verified int Uninitialized() { (int A, int B) x; x.A = 1; return x.A; }")]
    [InlineData("static verified int F(int[] x) { (x[0], x[1]) = (1, 2); return 1; }")]
    public void RequiresAFlatPrimitiveLayout(string program) => Fail("ZPH1002", program, dialect: true);

    [Fact]
    public void RejectsTupleResultsRequiringAnIndirectReturn()
    {
        var options = new VerificationOptions { NativeTarget = NativeTarget.LinuxX64 };
        VerificationResult result = Check("[Total, NoAlloc] static verified (long, long, int) Wide() => (0, 1, 2);",
            dialect: true, options);
        Assert.Equal("ZPH5001", Assert.Single(result.Diagnostics).Code);
        Assert.Null(result.NativeObject);
    }
}
