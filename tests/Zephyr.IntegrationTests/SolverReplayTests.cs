using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.Z3;
using Zephyr.CommandLine;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.IntegrationTests;

public sealed class SolverReplayTests
{
    private const int Timeout = 5_000;

    private static ProofObligation Requirement(bool possible = true) =>
        new("domain", "Entry is reachable.", SourceLocation.None, "sat",
            possible ? "(assert true)" : "(assert false)");

    private static ProofObligation Guarantee(bool valid = true) =>
        new("ZPH2001", "Postcondition holds.", SourceLocation.None, "unsat",
            valid ? "(assert false)" : "(assert true)");

    private static MethodVerification Method(string name, params ProofObligation[] checks) =>
        new(name, name, SourceLocation.None, "", [], [], [.. checks], true);

    [Theory]
    [InlineData("ZPH2001", "source")]
    [InlineData("ZPH2009", "reference")]
    [InlineData("ZPH4002", "comparison")]
    public void NeverAcceptsASpuriousArithmeticModelOrAnUnsatisfiableDomain(string kind, string layer)
    {
        // A variable mask stays opaque to the arithmetic relaxation. The
        // original bit-vector formula must still establish the identity.
        const string Mask = """
            (declare-const x (_ BitVec 32))
            (declare-const y (_ BitVec 32))
            (assert (not (= (bvadd (bvand x y) (bvor x y)) (bvadd x y))))
            """;
        ProofObligation valid = Guarantee() with { Kind = kind, Layer = layer, Query = Mask };
        Assert.Null(SolverReplay.Run([Method("Mask", valid)], 1, Timeout, default));
        var invalid = valid with { Query = Mask.Replace("bvor", "bvxor", StringComparison.Ordinal) };
        Assert.Contains("SATISFIABLE", SolverReplay.Run([Method("Mask", invalid)], 1, Timeout, default));
        var domain = Requirement() with { Query = Mask };
        Assert.Contains("UNSATISFIABLE", SolverReplay.Run([Method("Empty", domain)], 1, Timeout, default));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(8)]
    public void KeepsQueriesIsolatedWithinOneMethod(int jobs)
    {
        var checks = Enumerable.Range(0, 36)
            .Select(i => i % 2 == 0 ? Requirement() : Guarantee()).ToArray();
        var methods = ImmutableArray.Create(Method("Mixed", checks));
        Assert.Null(SolverReplay.Run(methods, jobs, Timeout, default));
        checks[^1] = Guarantee(false);
        string? error = SolverReplay.Run([Method("Mixed", checks)], jobs, Timeout, default);
        Assert.Contains("obligation 36 of Mixed", error);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(8)]
    public void FirstErrorInArchiveOrderWinsEvenAcrossMethodBoundaries(int jobs)
    {
        var early = Method("First", Requirement(), Guarantee(), Guarantee(false), Guarantee(false));
        var late = Method("Second", Requirement(false), Guarantee(false), Guarantee(false));
        string? error = SolverReplay.Run([early, late], jobs, Timeout, default);
        Assert.Contains("obligation 3 of First", error);
        Assert.Contains("SATISFIABLE", error);
        error = SolverReplay.Run([late, early], jobs, Timeout, default);
        Assert.Contains("obligation 1 of Second", error);
        Assert.Contains("UNSATISFIABLE", error);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void SolverErrorsRetainTheirExceptionTypeAndPosition(int jobs)
    {
        ProofObligation malformed = Guarantee() with { Query = "(assert missing)" };
        var early = Method("First", Guarantee(false), malformed);
        Assert.Contains("obligation 1 of First", SolverReplay.Run([early], jobs, Timeout, default));
        var later = Method("Second", malformed, Guarantee(false));
        Assert.Throws<Z3Exception>(() => SolverReplay.Run([later], jobs, Timeout, default));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void CancellationCannotReturnSuccess(int jobs)
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var method = Method("First", Requirement(), Guarantee());
        var error = Assert.ThrowsAny<OperationCanceledException>(() =>
            SolverReplay.Run([method], jobs, Timeout, source.Token));
        Assert.Equal(source.Token, error.CancellationToken);
    }
}
