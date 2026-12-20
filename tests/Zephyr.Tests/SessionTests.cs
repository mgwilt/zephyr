using System;
using System.Linq;
using System.Threading;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class SessionTests
{
    private const string Code = """
        static class Policy
        {
            private const int Minimum = 0;
            static verified int Nonnegative(int x) ensures result >= Minimum; => x < 0 ? 0 : x;
            static verified int Budget(int x) ensures result >= 0; => Nonnegative(x);
            static verified bool Allows(int x) ensures result == (x >= 1); => x > 0;
        }
        """;

    private readonly VerificationSession _session = new();
    private ZephyrCompilation _current = ZephyrCompilation.Create([SourceDocument.Parse("test.zcs", Code)]);

    private VerificationResult Edit(string text, VerificationOptions? options = null)
    {
        _current = _current.Replace(_current.Sources.Single(), SourceDocument.Parse("test.zcs", text));
        return _session.Verify(_current, options);
    }

    [Fact]
    public void RechecksOnlyEditedBodyAndRelocatesCaller()
    {
        VerificationResult before = _session.Verify(_current);
        Assert.True(before.Success);
        Assert.DoesNotContain(before.Methods, m => m.Reused);
        VerificationResult after = Edit(Code.Replace("x < 0 ? 0 : x", "\n        System.Math.Max(0, x)"));
        Assert.True(after.Success);
        Assert.False(after.Methods[0].Reused);
        Assert.True(after.Methods[1].Reused);
        Assert.True(after.Methods[2].Reused);
        Assert.Equal(before.Methods[1].Location.Line + 1, after.Methods[1].Location.Line);
        Assert.Equal(before.Methods[1].Obligations[^1].Location.Line + 1, after.Methods[1].Obligations[^1].Location.Line);
    }

    [Fact]
    public void ChangingPreconditionsInvalidatesClientsButNotUnrelatedMethods()
    {
        Assert.True(_session.Verify(_current).Success);
        VerificationResult after = Edit(Code.Replace("ensures result >= Minimum", "requires x > 0; ensures result >= Minimum"));
        Assert.False(after.Success);
        Assert.Equal("ZPH2002", Assert.Single(after.Diagnostics).Code);
        Assert.True(after.Methods[2].Reused);
        Assert.False(after.Methods[1].Reused);
    }

    [Fact]
    public void CachedLocalProofNeverHidesARejectedDependency()
    {
        Assert.True(_session.Verify(_current).Success);
        VerificationResult broken = Edit(Code.Replace("x < 0 ? 0 : x", "x"));
        Assert.False(broken.Success);
        Assert.False(broken.Methods[1].Verified);
        Assert.False(broken.Methods[1].Reused);
        Assert.Contains(broken.Diagnostics, e => e.Code == "ZPH1008");
        Assert.True(Edit(Code).Success);
    }

    [Fact]
    public void ChangingDeclarationsOrOptionsForcesFullVerification()
    {
        Assert.True(_session.Verify(_current).Success);
        VerificationResult changed = Edit(Code.Replace("Minimum = 0", "Minimum = 1"));
        Assert.DoesNotContain(changed.Methods, m => m.Reused);
        Assert.False(changed.Success);
        VerificationResult all = Edit(Code, new VerificationOptions { RequireAll = true });
        Assert.True(all.Success);
        Assert.DoesNotContain(all.Methods, m => m.Reused);
    }

    [Fact]
    public void NeverCachesEvidenceOrReusesSourceOnlyForIl()
    {
        Assert.True(_session.Verify(_current).Success);
        Assert.All(_session.Verify(_current).Methods, m => Assert.True(m.Reused));
        VerificationResult archive = _session.Verify(_current, new VerificationOptions { IncludeQueries = true });
        Assert.True(archive.Success);
        Assert.DoesNotContain(archive.Methods, m => m.Reused);
        Assert.All(archive.Methods.SelectMany(m => m.Obligations), o => Assert.NotNull(o.Query));
        VerificationResult cil = _session.Verify(_current, new VerificationOptions { CheckIntermediateLanguage = true });
        Assert.True(cil.Success);
        Assert.DoesNotContain(cil.Methods, m => m.Reused);
        Assert.NotEmpty(cil.VerifiedImage);
    }

    [Fact]
    public void ObservesCancellationEvenForCacheHits()
    {
        Assert.True(_session.Verify(_current).Success);
        CancellationToken token = new(true);
        Assert.ThrowsAny<OperationCanceledException>(() => _session.Verify(_current, cancellationToken: token));
    }
}
