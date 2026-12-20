using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class ContractIdentityTests : VerificationTest
{
    [Fact]
    public void DistinguishesBoundChangesFromTextEdits()
    {
        VerificationResult Limit(int ceiling) => Pass($$"""
            const int Ceiling = {{ceiling}};
            static verified int Grant(int n)
                requires n <= Ceiling;
                ensures result == n;
                => n;
            """, dialect: true);

        ContractLock reviewed = ContractLock.Create(Limit(3));
        ContractChange edit = Assert.Single(reviewed.Enforce(Limit(5)).Diagnostics).ContractChange!;
        Assert.Equal("binding", edit.Kind);
        Assert.NotEqual(edit.ReviewedHash, edit.CandidateHash);
        Assert.Equal(edit.ReviewedSignature, edit.CandidateSignature);
        Assert.Empty(edit.Removed);
        Assert.Empty(edit.Added);
    }

    [Fact]
    public void ReportsOneOrderedEditIncludingRepeatedClauses()
    {
        VerificationResult Limit(string middle) => Pass($$"""
            static verified int Grant(int n)
                requires n >= 0;
                {{middle}}
                ensures result == n;
                => n;
            """, dialect: true);
        ContractLock reviewed = ContractLock.Create(Limit("requires n >= 0; requires n < 10;"));
        VerificationResult proposed = Limit("requires n <= 8;");
        ContractChange edit = Assert.Single(reviewed.Enforce(proposed).Diagnostics).ContractChange!;
        Assert.Equal("clauses", edit.Kind);
        var clauses = reviewed.Methods[0].Contracts;
        Assert.Equal(edit.Removed, clauses.Skip(edit.ClauseOffset).Take(edit.Removed.Length));
        Assert.Equal(proposed.Methods[0].Contracts, clauses.Take(edit.ClauseOffset).Concat(edit.Added)
            .Concat(clauses.Skip(edit.ClauseOffset + edit.Removed.Length)));
    }

    [Fact]
    public void ReportsVisibilityChangesAndRenamedMethods()
    {
        ContractLock reviewed = ContractLock.Create(Pass("[Verified] public static int F() => 1;"));
        ContractChange visibility = Assert.Single(reviewed.Enforce(Pass("[Verified] private static int F() => 1;"))
            .Diagnostics).ContractChange!;
        Assert.Equal("signature", visibility.Kind);
        Assert.StartsWith("public", visibility.ReviewedSignature);
        Assert.StartsWith("private", visibility.CandidateSignature);
        VerificationResult renamed = reviewed.Enforce(Pass("[Verified] public static int G() => 1;"));
        Assert.Collection(renamed.Diagnostics,
            removed => Assert.Equal("removed", removed.ContractChange?.Kind),
            added => Assert.Equal("added", added.ContractChange?.Kind));
    }

    [Theory]
    [InlineData("Mode mode")]
    [InlineData("Mode[] channels")]
    [InlineData("ReadOnlySpan<Mode> channels")]
    [InlineData("(Mode Permission, int Id) request")]
    public void LocksEnumDefinitionsEvenWhenThereIsNoExplicitClause(string parameters)
    {
        VerificationResult Baseline(string storage, int value) =>
            Pass($$"""
                enum Mode : {{storage}} { Read = 0, Write = {{value}} }
                [Verified] static bool Grant({{parameters}}) => true;
                """);
        VerificationResult original = Baseline("byte", 1);
        var reviewed = ContractLock.Create(original);
        Assert.Contains("enum Subject.Mode : byte { Read = 0, Write = 1 }", original.Methods.Single().Contracts);
        Assert.True(reviewed.Enforce(Baseline("byte", 1)).Success);
        Assert.Equal("ZPH3001", Assert.Single(reviewed.Enforce(Baseline("uint", 1)).Diagnostics).Code);
        Assert.Equal("ZPH3001", Assert.Single(reviewed.Enforce(Baseline("byte", 2)).Diagnostics).Code);
    }

    [Theory]
    [InlineData("Guard")]
    [InlineData("Contract")]
    [InlineData("ExclusiveAttribute")]
    public void SourceCannotReplaceVerificationInfrastructure(string name)
    {
        string source = $$"""
            namespace Zephyr { public class {{name}} { } }
            static class Subject { [Zephyr.Verified] public static int F() => 0; }
            """;
        ZephyrCompilation input = ZephyrCompilation.Create([SourceDocument.Parse("local.cs", source)]);
        VerificationResult result = new ZephyrVerifier().Verify(input);
        Assert.Contains(result.Diagnostics, error => error.Code == "ZPH1002" && error.Message.Contains(name, StringComparison.Ordinal));
        Assert.False(result.Success);
    }

    [Fact]
    public void FrameworkAssemblyNameCannotMakeALocalMethodAnIntrinsic()
    {
        const string Source = """
            namespace System { public static class Math { public static int Abs(int value) => -1; } }
            static class Subject
            {
                static verified int F(int x)
                    requires x >= 0;
                    ensures result == x;
                    => System.Math.Abs(x);
            }
            """;
        var input = ZephyrCompilation.Create([SourceDocument.Parse("local.zcs", Source)], assemblyName: "System.Memory");
        VerificationResult result = new ZephyrVerifier().Verify(input);
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.Code == "ZPH1006");
    }

    [Fact]
    public void GeneratedGuardUsesTheBoundAliasAndActiveFileLocalBranch()
    {
        const string Source = """
            #define STRICT
            using Zephyr;
            namespace Host
            {
                using Limit = Thresholds;
                static class Thresholds { public const int Ceiling = 4; }
                namespace Agent
                {
                    static class Thresholds { public const int Ceiling = 400; }
                    public static partial class Policy
                    {
                        [Verified, CheckedEntryPoint]
                        private static int Charge(int cost)
                        {
                            Contract.Requires(cost >= 0 &&
            #if STRICT
                                cost <= Limit.Ceiling
            #else
                                cost < 100
            #endif
                            );
                            Contract.Ensures(Contract.Result<int>() <= 4);
                            return cost;
                        }
                    }
                }
            }
            """;
        var input = ZephyrCompilation.Create([SourceDocument.Parse("guard.cs", Source)]);
        VerificationResult result = new ZephyrVerifier().Verify(input);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        using var image = new MemoryStream();
        Assert.True(input.Compilation.Emit(image).Success);
        Type type = Assembly.Load(image.ToArray()).GetType("Host.Agent.Policy", throwOnError: true)!;
        var charge = type.GetMethod("ChargeChecked")!.CreateDelegate<Func<int, int>>();
        Assert.Equal(4, charge(4));
        Assert.Throws<ArgumentException>(() => charge(5));
    }
}
