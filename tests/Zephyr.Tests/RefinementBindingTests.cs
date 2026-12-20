using System;
using System.Linq;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class RefinementBindingTests
{
    private const string Domain = """
        namespace Domain;
        public static partial class Bounds
        {
            public static refinement Size(int value) => value >= 0 && value <= 50;
            public static refinement Within(int count, int limit) => count >= 0 && count <= limit;
        }
        """;

    private const string Client = """
        using static Domain.Bounds;
        using Limits = Domain.Bounds;
        namespace Host;
        public static partial class Planner
        {
            [Zephyr.CheckedEntryPoint]
            private static verified Size Remaining(Domain.Bounds.Size limit, Limits.Within<limit> used)
            {
                Within<limit> free = limit - used;
                return free;
            }
            public static verified int Run() => Remaining(50, 7);
        }
        """;
    private static readonly VerificationOptions s_options = new() { CheckIntermediateLanguage = true, RequireAll = true };

    private static VerificationResult Pass(ZephyrCompilation compilation)
    {
        VerificationResult result = new ZephyrVerifier().Verify(compilation, s_options);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return result;
    }

    [Fact]
    public void BindsQualifiedPartialAndImportedRulesBeforeGeneratingGuards()
    {
        const string More = """
            namespace Domain;
            public static partial class Bounds
            {
                public static Size Identity(Size value) => value;
            }
            """;
        SourceDocument first = SourceDocument.Parse("A.zcs", Domain);
        SourceDocument second = SourceDocument.Parse("B.zcs", Client);
        SourceDocument third = SourceDocument.Parse("C.zcs", More);
        foreach (var sources in new[] { new[] { first, second, third }, new[] { third, second, first } })
        {
            var input = ZephyrCompilation.Create(sources);
            Assert.Equal(5, Pass(input).Methods.Length);
            Assert.NotSame(second, input.Resolve(second));
            Assert.Contains("global::Domain.Bounds.Within(used, limit)", input.Resolve(second).Tree.ToString());
            Assert.Contains("global::Domain.Bounds.Size(limit)", input.Resolve(second).Tree.ToString());
            Assert.Contains("global::Domain.Bounds.Within(free, limit)", input.Resolve(second).Tree.ToString());
            Assert.Contains("Domain.Bounds.Size limit", second.Tree.ToString());
            Assert.Contains("RemainingChecked", input.Compilation.SyntaxTrees.Last().ToString());
        }
    }

    [Fact]
    public void ChangesAndDeletesRulesWithoutKeepingGeneratedPreconditions()
    {
        var rules = SourceDocument.Parse("A.zcs", Domain);
        var user = SourceDocument.Parse("B.zcs", Client);
        var original = ZephyrCompilation.Create([rules, user]);
        var session = new VerificationSession();
        Assert.True(session.Verify(original, s_options).Success);
        var tighter = SourceDocument.Parse("A.zcs", Domain.Replace("<= 50", "< 50"));
        var updated = original.Replace(rules, tighter);
        var issue = Assert.Single(session.Verify(updated, s_options).Diagnostics);
        Assert.Equal("ZPH2002", issue.Code);
        Assert.Equal("B.zcs", issue.Location.Path);
        Assert.Equal("B.zcs", issue.Related!.Path);
        var fixedCaller = updated.Replace(original.Resolve(user), SourceDocument.Parse("B.zcs", Client.Replace("50, 7", "49, 7")));
        Assert.True(session.Verify(fixedCaller, s_options).Success);
        var removed = fixedCaller.Replace(tighter, SourceDocument.Parse("A.zcs", Domain.Replace("Size(", "Count(")));
        Assert.DoesNotContain("global::Domain.Bounds.Size(", removed.Sources.Last().Tree.ToString());
        Assert.False(session.Verify(removed, s_options).Success);
        Assert.True(session.Verify(original, s_options).Success);
    }

    [Fact]
    public void AChangeOfStorageRebindsTheSignatureInAnUneditedConsumer()
    {
        const string User = "using static Domain.Bounds; static class C { static verified Size Identity(Size n) => n; }";
        var rules = SourceDocument.Parse("A.zcs", Domain);
        var user = SourceDocument.Parse("B.zcs", User);
        var before = ZephyrCompilation.Create([user, rules]);
        var baseline = Pass(before);
        Assert.Contains("int Identity(int n)", before.Resolve(user).Tree.ToString());
        var after = before.Replace(rules, SourceDocument.Parse("A.zcs", Domain.Replace("int value", "long value")));
        Assert.Contains("long Identity(long n)", after.Resolve(user).Tree.ToString());
        var result = Pass(after);
        Assert.False(ContractLock.Create(baseline).Enforce(result).Success);
    }

    [Fact]
    public void ResolvesAStorageAliasInItsDefiningScope()
    {
        string definition = "using Token = System.UInt16;\n" + Domain.Replace("int value", "Token value");
        var rules = SourceDocument.Parse("A.zcs", definition);
        var caller = SourceDocument.Parse("B.zcs",
            "using Token = System.SByte; static class C { static verified Domain.Bounds.Size F(Domain.Bounds.Size v) => v; }");
        var compilation = ZephyrCompilation.Create([rules, caller]);
        Assert.Contains("ushort F(ushort v)", compilation.Resolve(caller).Tree.ToString());
        Pass(compilation);
    }

    [Fact]
    public void LeavesOrdinaryCSharpAndSuccessfullyBoundTypesUntouched()
    {
        const string Source = """
            using Size = System.Int32;
            using static Domain.Bounds;
            static class Host { static verified Size Number() => -1; }
            """;
        var file = SourceDocument.Parse("Caller.zcs", Source);
        var declaration = SourceDocument.Parse("Domain.zcs", Domain);
        var compilation = ZephyrCompilation.Create([declaration, file]);
        Assert.Same(file, compilation.Resolve(file));
        Pass(compilation);
        var csharp = SourceDocument.Parse("Caller.cs", "class C { [Zephyr.Verified] static Domain.Bounds.Size F() => 1; }");
        var plain = ZephyrCompilation.Create([declaration, csharp]);
        Assert.Same(csharp, plain.Resolve(csharp));
        Assert.False(new ZephyrVerifier().Verify(plain, s_options).Success);
    }

    [Fact]
    public void DoesNotCaptureInaccessibleOrAmbiguousRules()
    {
        var consumer = SourceDocument.Parse("Caller.zcs", Client);
        var hidden = SourceDocument.Parse("A.zcs", Domain.Replace("public static refinement", "private static refinement"));
        Assert.False(new ZephyrVerifier().Verify(ZephyrCompilation.Create([consumer, hidden])).Success);
        var other = SourceDocument.Parse("Other.zcs", Domain.Replace("Domain", "B"));
        var both = SourceDocument.Parse("Both.zcs", "using static B.Bounds;\n" + Client);
        var input = ZephyrCompilation.Create([SourceDocument.Parse("Rules.zcs", Domain), other, both]);
        Assert.False(new ZephyrVerifier().Verify(input).Success);
    }
}
