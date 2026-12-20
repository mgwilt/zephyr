using System;
using System.Linq;
using System.Reflection;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class RecordTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    private const string Types = """
        public enum Verdict : sbyte { Denied = -1, Review = 0, Allowed = 1 }
        public readonly record struct Grant(int Tokens, Verdict Decision, bool Run);
        """;

    private const string Policy = """
        public static refinement Safe(Grant g) => g.Tokens >= 0 && (g.Run
            ? g.Decision == Verdict.Allowed : g.Tokens == 0);

        [NoAlloc, Total, Pure]
        static verified Safe Plan(int requested, Verdict decision)
            requires requested >= 0;
            ensures result.Run == (decision == Verdict.Allowed);
            ensures result.Tokens == (result.Run ? requested : 0);
            ensures result.Decision == decision;
            => decision == Verdict.Allowed
                ? new(requested, decision, true) : new Grant(Decision: decision, Run: false, Tokens: 0);

        [Total, Pure, NoAlloc, CheckedEntryPoint]
        private static verified Safe Limit(Safe grant, int cap)
            requires cap >= 0;
            ensures result.Run == grant.Run && result.Decision == grant.Decision;
            ensures result.Tokens == Math.Min(grant.Tokens, cap);
        {
            Safe copy = grant;
            if (copy.Tokens > cap)
            {
                copy = copy with { Tokens = cap };
            }
            return copy;
        }

        static verified int Cost(int requested, Verdict decision, int cap)
            requires cap >= 0 && requested >= 0;
            ensures result == (decision == Verdict.Allowed ? Math.Min(requested, cap) : 0);
            => Limit(Plan(requested, decision), cap).Tokens;
        """;

    [Fact]
    public void ComposesNamedRecordRefinementsAndGeneratedGuards()
    {
        VerificationResult result = Pass(Types + Policy, dialect: true);
        var limit = result.Methods.Single(m => m.Method.Contains(".Limit(", StringComparison.Ordinal));
        Assert.Contains(limit.Contracts, c => c.StartsWith("readonly record struct Subject.Grant(", StringComparison.Ordinal));
        Assert.Contains(limit.Contracts, c => c.StartsWith("enum Subject.Verdict", StringComparison.Ordinal));
        Assert.Contains(limit.Obligations, o => o.Kind == "ZPH2019");
    }

    [Theory]
    [InlineData("static verified Grant Copy(Grant g) ensures result == g; => g with { };")]
    [InlineData("static verified Grant Empty() ensures result == default; => new();")]
    [InlineData("static verified Grant Init(int n) ensures result == new Grant(n, 0, false); => new() { Tokens = n };")]
    [InlineData("static verified Grant Mark(Grant g) ensures result.Run && result.Tokens == g.Tokens; => g with { Run = true };")]
    [InlineData("static verified bool Equal(Grant x, Grant y) ensures result == (x == y); => x.Equals(y);")]
    [InlineData("static verified bool Diff(Grant x, Grant y) ensures result == !x.Equals(y); => x != y;")]
    [InlineData("static verified bool Valid(Grant g) ensures result == (g.Tokens > 0 && g.Run); => g is { Tokens: > 0, Run: true };")]
    [InlineData("static verified bool Valid(Grant g) ensures result == (g.Tokens > 0 && g.Run); => g is (> 0, _, true);")]
    [InlineData("static verified int Cost(Grant g) ensures result == g.Tokens; { var (n, _, _) = g; return n; }")]
    [InlineData("static verified int Cost(Grant g) ensures result == g.Tokens; => g switch { (var n, _, _) => n };")]
    [InlineData("static verified Grant Copy(Grant g) ensures result.Equals(g); => new(g.Tokens, g.Decision, g.Run);")]
    public void PositionalRecordsHaveValueSemantics(string method) => Pass(Types + method, dialect: true, s_il);

    [Fact]
    public void WithReadsTheOldCopyInBothAssignments() =>
        Pass("""
            public readonly record struct Limits(int Budget, int Spent);
            static verified Limits Swap(Limits p)
                ensures result == new Limits(p.Spent, p.Budget);
            {
                var previous = p;
                p = p with { Budget = p.Spent, Spent = p.Budget };
                assert p.Budget == previous.Spent && p.Spent == previous.Budget;
                return p;
            }
            """, dialect: true, s_il);

    [Fact]
    public void ReportsTheFieldThatBreaksAFieldDependentRefinement()
    {
        var failure = Fail("ZPH2019", Types + """
            static refinement Within(int reserved, int max) => reserved >= 0 && reserved <= max;
            static verified void Reduce(Grant grant, Within<grant.Tokens> reserved)
                requires reserved > 0;
            {
                grant = grant with { Tokens = 0 };
            }
            """, dialect: true);
        Assert.Equal("0", failure.Counterexample!["$local.grant.Tokens"]);
        Assert.NotEqual("0", failure.Counterexample["$local.reserved"]);
    }

    [Fact]
    public void AChangedPropertyIsVisibleAtTheCallerAndDuringReview()
    {
        const string Source = """
            public readonly record struct Ticket(int Tokens, int Price);
            static verified Ticket Identity(Ticket request) ensures result == request; => request;
            """;
        var failure = Fail("ZPH2001", Source.Replace("=> request;", "=> request with { Tokens = 0 };"), dialect: true);
        Assert.NotEqual("0", failure.Counterexample!["request.Tokens"]);
        Assert.Equal("0", failure.Counterexample["$result.Tokens"]);
        var before = Pass(Source, dialect: true);
        var after = Pass(Source.Replace("int Tokens, int Price", "int Price, int Tokens"), dialect: true);
        Assert.Equal("ZPH3001", Assert.Single(ContractLock.Create(before).Enforce(after).Diagnostics).Code);
        var incompatible = new ZephyrVerifier().Refine(Compile(Source), Compile(Source.Replace("int Price", "long Price")));
        Assert.Equal("ZPH3005", Assert.Single(incompatible.Diagnostics).Code);
    }

    [Theory]
    [InlineData("record class R(int Value);")]
    [InlineData("record struct R(int Value);")]
    [InlineData("readonly record struct R(string Value);")]
    [InlineData("readonly record struct R(int Value = 10);")]
    [InlineData("readonly record struct R(int Value) { public int Extra { get; } }")]
    [InlineData("readonly record struct R(int Value) { public int Value => 42; }")]
    [InlineData("readonly record struct R(int Value) { public bool Equals(R other) => true; }")]
    [InlineData("readonly record struct R(int Value) { public R() : this(1) { } }")]
    [InlineData("readonly record struct R((int, bool) Pair);")]
    [InlineData("readonly record struct R(int A,int B,int C,int D,int E,int F,int G,int H);")]
    public void RejectsMutableOrCustomRecordSemantics(string declaration) =>
        Fail("ZPH1002", declaration + " static verified R Copy(R record) => record;", dialect: true);

    [Fact]
    public void CheckedBoundaryRejectsAnInconsistentRecord()
    {
        VerificationResult result = Pass(Types + Policy, dialect: true, s_il);
        Type owner = Assembly.Load(result.VerifiedImage.ToArray()).GetType("Subject")!;
        MethodInfo limit = owner.GetMethod("LimitChecked")!;
        Type ticket = owner.GetNestedType("Grant")!;
        object Good(int n, int decision) => Activator.CreateInstance(ticket, n,
            Enum.ToObject(owner.GetNestedType("Verdict")!, decision), true)!;
        object valid = limit.Invoke(null, [Good(500, 1), 40])!;
        Assert.Equal(40, ticket.GetProperty("Tokens")!.GetValue(valid));
        var invalid = Assert.Throws<TargetInvocationException>(() => limit.Invoke(null, [Good(500, -1), 40]));
        Assert.IsType<ArgumentException>(invalid.InnerException);
    }

    private static ZephyrCompilation Compile(string members) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Records.zcs", "public static class Subject { " + members + " }")]);
}
