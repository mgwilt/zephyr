using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class LibraryTests
{
    [Fact]
    public void TheVerifiedLibrarySuppliesAResultDependency()
    {
        const string policy = """
            public static class Policy
            {
                [Total, Pure]
                public static verified byte Code(int kind, int id)
                    depends on kind;
                    => kind == 7 ? (byte)1 : (byte)0;
            }
            """;
        const string caller = """
            public static class Log
            {
                [Total, Pure]
                public static verified byte Event(int kind, int id)
                    depends on kind;
                    => Policy.Code(kind, id);
            }
            """;
        Check(Compile("Log", caller, Library("Policy", policy)));
        var widened = Library("Policy", policy.Replace("on kind;", "on (kind, id);"));
        var failure = new ZephyrVerifier().Verify(Compile("Log", caller, widened));
        Assert.Contains(failure.Diagnostics, issue => issue.Code == "ZPH2021");
        var broken = Library("Policy", policy.Replace("kind == 7", "id == 7"));
        Assert.False(new ZephyrVerifier().Verify(Compile("Log", caller, broken)).Success);
    }

    private const string Policies = """
        namespace Dispatch;
        public static class Policy
        {
            private static model bool Nonnegative(int budget) => budget >= 0;
            public static model bool Allowed(int budget) => Nonnegative(budget) && budget <= 100;
            [Total, NoAlloc, Pure]
            public static verified int Grant(int budget)
                requires Allowed(budget);
                ensures result == budget + 1;
                => checked(budget + 1);
            [Total, NoAlloc, Pure]
            public static verified long Grant(long budget)
                ensures result == budget;
                => budget;
        }
        """;

    private const string Runner = """
        public static class Runner
        {
            [Total, NoAlloc, Pure]
            public static verified int Next(int budget)
                requires Dispatch.Policy.Allowed(budget);
                ensures result > 0 && result <= 101;
                => Dispatch.Policy.Grant(budget);
        }
        """;

    private static ZephyrCompilation Compile(string name, string text, params ZephyrLibrary[] libraries) =>
        ZephyrCompilation.Create([SourceDocument.Parse(name + ".zcs",
            "using System; using Zephyr; using static Zephyr.Contract;\n" + text)], name, libraries: libraries);

    private static ImmutableArray<byte> Emit(ZephyrCompilation source)
    {
        using var stream = new MemoryStream();
        var emission = source.Compilation.Emit(stream);
        Assert.True(emission.Success, string.Join("\n", emission.Diagnostics));
        return ImmutableArray.Create(stream.ToArray());
    }

    private static ZephyrLibrary Library(string name, string text, params ZephyrLibrary[] dependencies)
    {
        ZephyrCompilation input = Compile(name, text, dependencies);
        return new ZephyrLibrary(input, Emit(input));
    }

    private static VerificationResult Check(ZephyrCompilation compilation)
    {
        VerificationResult result = new ZephyrVerifier().Verify(compilation);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.All(result.Methods, method => Assert.NotNull(method.CilSha256));
        return result;
    }

    [Fact]
    public void ChecksImplementationsOverloadsAndPrivateModels()
    {
        ZephyrCompilation runner = Compile("Agent", Runner, Library("Rules", Policies));
        VerificationResult result = Check(runner);
        Assert.Equal(5, result.Methods.Length);
        MethodVerification next = result.Methods[^1];
        Assert.Contains("[Rules]Dispatch.Policy.Grant(int)", next.Dependencies);
        Assert.DoesNotContain("[Rules]Dispatch.Policy.Grant(long)", next.Dependencies);
        Assert.Contains("[Rules]Dispatch.Policy.Nonnegative(int)", next.Dependencies);
        Assert.False(result.VerifiedImage.IsEmpty);
        Assert.True(new ZephyrVerifier().Refine(runner, runner).Success);
        Assert.True(new ZephyrVerifier().Compare(runner, runner).Success);
    }

    [Fact]
    public void AnEquivalentBodyCannotChangeTheExportedTypeSpellingOrParameterNames()
    {
        const string Text = """
            public static class Rules
            {
                public static refinement Credits(int balance) => balance >= 0;
                [Total, Pure] public static verified int Balance(int n) => n;
            }
            """;
        const string Caller = "static class Runner { static verified int Run(int n) => Rules.Balance(n); }";
        ZephyrLibrary rules = Library("Policies", Text);
        Check(Compile("Run", Caller, rules));
        foreach (string candidate in new[] { Text.Replace("refinement", "model bool"),
            Text.Replace("balance", "amount"), Text.Replace("[Total, Pure]", "[Total]") })
        {
            var image = new ZephyrLibrary(rules.Source, Emit(Compile("Policies", candidate)));
            var rejected = new ZephyrVerifier().Verify(Compile("Run", Caller, image));
            Assert.Equal("ZPH1013", Assert.Single(rejected.Diagnostics).Code);
            Assert.Empty(rejected.VerifiedImage);
        }
    }

    [Fact]
    public void PositionalRecordsRequireAProducerThatCheckedTheirGeneratedMembers()
    {
        const string Policy = """
            namespace Dispatch;
            public enum Decision : byte { Reject, Run }
            public readonly record struct Plan(Decision Action, int Count, bool Allowed);
            public static class Policy
            {
                public static refinement Valid(Plan p) => p.Count >= 0 && p.Allowed == (p.Action == Decision.Run);
                public static verified Valid Grant(bool approved, int count)
                    requires count >= 0;
                    ensures result.Count == count && result.Allowed == approved;
                    => new(approved ? Decision.Run : Decision.Reject, count, approved);
            }
            """;
        const string Consumer = """
            using Dispatch;
            static class Runner
            {
                static verified Policy.Valid Disable(bool approved)
                    ensures result == new Plan(Decision.Reject, 1, false);
                {
                    var p = Policy.Grant(approved, 1);
                    var (_, size, allowed) = p;
                    assert size == 1 && allowed == approved;
                    return p with { Action = Decision.Reject, Allowed = false };
                }
                static verified bool Matches(Plan x, Plan y)
                    ensures result == x.Equals(y);
                    => x == y;
            }
            """;
        var library = Library("Rules", Policy);
        Check(Compile("Agent", Consumer, library));

        const string Bare = "static class C { static verified int Read(Dispatch.Plan plan) => plan.Count; }";
        var uncheckedInput = ZephyrCompilation.Create([SourceDocument.Parse("Reader.zcs", Bare)], "Reader",
            references: ZephyrCompilation.DefaultReferences.Add(library.Reference));
        var verifier = new ZephyrVerifier();
        Assert.Equal("ZPH1016", Assert.Single(verifier.Verify(uncheckedInput).Diagnostics).Code);
        var tampered = new ZephyrLibrary(library.Source,
            Emit(Compile("Rules", Policy.Replace("int Count, bool Allowed);",
                "int Count, bool Allowed) { public int Count => 42; }"))));
        Assert.Equal("ZPH4001", Assert.Single(verifier.Verify(Compile("Agent", Consumer, tampered)).Diagnostics).Code);
    }

    [Fact]
    public void PublicTupleNamesArePartOfTheImportedContract()
    {
        const string Text = """
            public static class Rules
            {
                public static verified (int Left, int Cost) Debit((int Budget, int Price) item)
                    requires item.Price >= 0 && item.Price <= item.Budget;
                    ensures result == (item.Budget - item.Price, item.Price);
                    => (item.Budget - item.Price, item.Price);
            }
            """;
        const string Caller = """
            static class Runner
            {
                static verified bool Fits(int available, int request)
                    requires available >= 0 && request >= 0;
                    ensures result == (request <= available);
                    => request <= available && Rules.Debit((available, request)).Left >= 0;
            }
            """;
        ZephyrLibrary rules = Library("Policies", Text);
        Check(Compile("Run", Caller, rules));
        foreach (string renamed in new[] { Text.Replace("Cost", "Spent"), Text.Replace("Budget", "Credit") })
        {
            var mismatch = new ZephyrLibrary(rules.Source, Emit(Compile("Policies", renamed)));
            var result = new ZephyrVerifier().Verify(Compile("Run", Caller, mismatch));
            Assert.Equal("ZPH1013", Assert.Single(result.Diagnostics).Code);
            Assert.Empty(result.VerifiedImage);
        }
    }

    [Fact]
    public void ReportsTheOriginalDeclarationAndCallerWitness()
    {
        var library = Library("Rules", Policies);
        ZephyrCompilation input = Compile("Agent", Runner.Replace("requires Dispatch.Policy.Allowed(budget);", ""), library);
        VerificationResult result = new ZephyrVerifier().Verify(input);
        var error = Assert.Single(result.Diagnostics);
        Assert.Equal("ZPH2002", error.Code);
        Assert.NotNull(error.Counterexample);
        Assert.Equal("Agent.zcs", error.Location.Path);
        Assert.Equal("Rules.zcs", error.Related?.Path);
        Assert.Contains("Allowed(budget)", error.Message);
        Assert.Empty(result.VerifiedImage);
    }

    [Fact]
    public void ResolvesNestedEnumOverloadsAndTupleFieldsAcrossAssemblyBoundaries()
    {
        const string Rules = """
            namespace Actions;
            public static class Rules
            {
                public enum Grant : byte { Read = 1 }
                public enum Task : byte { Inspect = 1 }
                public static verified int Id(Grant grant) ensures result == 1; => 1;
                public static verified int Id(Task task) ensures result == 2; => 2;
                public static verified (Task Work, Grant Scope) Pair(Task task, Grant grant)
                    ensures result == (task, grant);
                    => (task, grant);
                public static verified bool MayRead(ReadOnlySpan<Grant> grants)
                    requires grants.Length > 0;
                    ensures result == (grants[0] == Grant.Read);
                    => grants[0] == Grant.Read;
            }
            """;
        const string Caller = """
            using Actions;
            public static class Runner
            {
                public static verified int Dispatch(Rules.Task task, ReadOnlySpan<Rules.Grant> grants)
                    requires grants.Length > 0;
                    ensures result == (grants[0] == Rules.Grant.Read ? 12 : 0);
                {
                    if (!Rules.MayRead(grants)) return 0;
                    var (work, scope) = Rules.Pair(task, grants[0]);
                    return Rules.Id(scope) * 10 + Rules.Id(work);
                }
            }
            """;
        var library = Library("Actions", Rules);
        Assert.Equal(5, Check(Compile("Agent", Caller, library)).Methods.Length);
        var swapped = new ZephyrLibrary(library.Source, Emit(Compile("Actions", Rules.Replace("Read = 1", "Read = 3"))));
        var result = new ZephyrVerifier().Verify(Compile("Agent", Caller, swapped));
        Assert.False(result.Success);
        Assert.Empty(result.VerifiedImage);
    }

    [Theory]
    [InlineData("return (int)grant;", "Rules.Grant grant", "(int)grant")]
    [InlineData("return (int)Rules.Grant.Read;", "", "(int)Rules.Grant.Read")]
    public void ChecksImportedEnumValuesEvenWhenDependencyMethodsDoNotUseThem(
        string body, string parameters, string expected)
    {
        const string Rules = """
            public static class Rules
            {
                public enum Grant : byte { Read = 1 }
                public static verified int Zero() => 0;
            }
            """;
        var client = $$"""
            public static class Agent
            {
                public static verified int Run({{parameters}})
                    ensures result == {{expected}};
                { {{body}} }
            }
            """;
        var library = Library("Policy", Rules);
        Check(Compile("Agent", client, library));
        var swapped = new ZephyrLibrary(library.Source, Emit(Compile("Policy", Rules.Replace("Read = 1", "Read = 3"))));
        var result = new ZephyrVerifier().Verify(Compile("Agent", client, swapped));
        Assert.False(result.Success);
        Assert.Empty(result.VerifiedImage);
    }

    [Fact]
    public void ImportsWritesAndProvesTheUnchangedTail()
    {
        var writer = Library("Store", """
            public static class Log
            {
                [Total, NoAlloc]
                public static verified void Tag(Span<int> data)
                    requires data.Length > 0;
                    modifies data[..1];
                    ensures data[0] == 7;
                { data[0] = 7; }
            }
            """);
        Check(Compile("Agent", """
            public static class Append
            {
                [Total, NoAlloc]
                public static verified void First(Span<int> data)
                    requires data.Length >= 2;
                    modifies data[..1];
                    ensures data[0] == 7 && data[1] == old(data[1]);
                { Log.Tag(data); }
            }
            """, writer));
    }

    [Fact]
    public void RechecksInsteadOfTrustingSourceOrAttributes()
    {
        // Both implementations satisfy this weaker clause. Only one matches
        // the source semantics, which is independently required of the DLL.
        var library = Library("Rules", Policies.Replace("result == budget + 1", "result >= budget"));
        var changed = Library("Rules", Policies.Replace("checked(budget + 1)", "budget"));
        foreach (ZephyrLibrary invalid in new[] { changed, new ZephyrLibrary(library.Source, changed.Image) })
        {
            var input = Compile("Agent", Runner, invalid);
            VerificationResult result = new ZephyrVerifier().Verify(input);
            var error = Assert.Single(result.Diagnostics);
            Assert.Equal(invalid == changed ? "ZPH2001" : "ZPH4002", error.Code);
            Assert.Equal("Rules.zcs", error.Location.Path);
            Assert.Empty(result.VerifiedImage);
        }
    }

    [Fact]
    public void BindsAssemblyVersionAndCallToken()
    {
        var library = Library("Rules", Policies);
        var other = Library("Rules", "[assembly: System.Reflection.AssemblyVersion(\"2.0.0.0\")]\n" + Policies);
        var verifier = new ZephyrVerifier();
        VerificationResult mismatch = verifier.Verify(Compile("Agent", Runner, new ZephyrLibrary(library.Source, other.Image)));
        Assert.Equal("ZPH1013", Assert.Single(mismatch.Diagnostics).Code);
        VerificationResult redirected = verifier.VerifyImage(Compile("Agent", Runner, library), Emit(Compile("Agent", Runner, other)));
        Assert.Equal("ZPH4001", Assert.Single(redirected.Diagnostics).Code);
        var changed = verifier.Compare(Compile("Agent", Runner, library), Compile("Agent", Runner, other));
        Assert.Equal("ZPH1013", Assert.Single(changed.Diagnostics).Code);
    }

    [Fact]
    public void RejectsDuplicateAssemblyProvidersAndNativeLinking()
    {
        var library = Library("Rules", Policies);
        Assert.Throws<ArgumentException>(() => Compile("Agent", Runner, library, library));
        Assert.Throws<ArgumentException>(() => Compile("Rules", Runner, library));
        var result = new ZephyrVerifier().Verify(Compile("Agent", Runner, library), new() { NativeTarget = NativeTarget.LinuxX64 });
        Assert.Equal("ZPH1013", Assert.Single(result.Diagnostics).Code);
    }

    [Fact]
    public void DiamondHasOneCheckedDefinitionAndNoImplicitTrustOfAShadowCopy()
    {
        var rules = Library("Rules", Policies);
        var left = Library("RunnerA", Runner.Replace("Runner", "RunnerA"), rules);
        ZephyrLibrary Right(ZephyrLibrary reference) => Library("RunnerB", Runner.Replace("Runner", "RunnerB"), reference);
        ZephyrCompilation Join(ZephyrLibrary right) => Compile("Agent", """
            public static class Combine
            {
                [Total, NoAlloc, Pure]
                public static verified int Both(int n)
                    requires n >= 0 && n <= 100;
                    ensures result >= 2 && result <= 202;
                    => checked(RunnerA.Next(n) + RunnerB.Next(n));
            }
            """, left, right);
        Assert.Equal(7, Check(Join(Right(rules))).Methods.Length);
        var rejected = new ZephyrVerifier().Verify(Join(Right(Library("Rules", Policies))));
        Assert.Equal("ZPH1013", Assert.Single(rejected.Diagnostics).Code);
    }

    [Fact]
    public void RejectsUnverifiedExportsEvenAlongsideVerifiedOnes()
    {
        var library = Library("Rules", Policies + "\npublic static class Other { public static int Run(int n) => n; }");
        var input = Compile("Agent", Runner.Replace("Dispatch.Policy.Grant(budget)", "Dispatch.Other.Run(budget)"), library);
        Assert.Equal("ZPH1006", Assert.Single(new ZephyrVerifier().Verify(input).Diagnostics).Code);
        VerificationResult strict = new ZephyrVerifier().Verify(Compile("Agent", Runner, library), new() { RequireAll = true });
        Assert.Equal("ZPH1001", Assert.Single(strict.Diagnostics).Code);
    }

    [Fact]
    public void NeverReusesTheSessionOrLosesSourcesOnReplace()
    {
        var session = new VerificationSession();
        var original = Compile("Agent", Runner, Library("Rules", Policies));
        Assert.True(session.Verify(original).Success);
        Assert.All(session.Verify(original).Methods, m => Assert.False(m.Reused));
        var changed = original.Replace(original.Sources.Single(), SourceDocument.Parse("Agent.zcs",
            original.Sources.Single().Text.ToString().Replace("<= 101", "< 101")));
        Assert.Equal("ZPH2001", Assert.Single(session.Verify(changed).Diagnostics).Code);
    }
}
