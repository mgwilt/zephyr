using System;
using System.Collections.Immutable;
using System.IO;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class BorrowingTests : VerificationTest
{
    private const string Body = """
        [Total, Pure, NoAlloc]
        static verified Span<int> Body(Span<int> record)
            requires record.Length >= 2;
            borrows record[1..^1];
            ensures result.Length == record.Length - 2;
            => record.Slice(1, record.Length - 2);
        """;

    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    [Fact]
    public void ComposesBorrowsAndEnforcesCallerWriteScope()
    {
        const string caller = """
            [Total, NoAlloc]
            static verified void Set(Span<int> record, int value)
                requires record.Length >= 5;
                modifies record.Slice(2, 1);
                ensures record[2] == value;
                ensures record[1] == old(record[1]);
            {
                Span<int> center = Body(Body(record));
                center[0] = value;
            }
            """;
        Pass(Body + caller, dialect: true, s_il);
        Fail("ZPH2011", Body + caller.Replace("Body(Body(record))", "Body(record)"), dialect: true);
        Fail("ZPH2011", Body + caller.Replace("modifies record.Slice(2, 1);", ""), dialect: true);
    }

    [Fact]
    public void RefusesAliasToTheWrongInputEvenWithTheSameContents()
    {
        var error = Fail("ZPH2014", """
            static verified ReadOnlySpan<byte> First(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
                requires a.Length == 1 && b.Length == 1 && a[0] == b[0];
                requires Disjoint(a, b);
                borrows a;
                => b;
            """, dialect: true);
        Assert.NotEqual(error.Counterexample!["$borrow.Start"], error.Counterexample["$result.Start"]);
        Assert.NotNull(error.Related);
    }

    [Fact]
    public void ValidatesTheDeclaredSliceBeforeApplyingItAtACallSite()
    {
        Fail("ZPH2005", Body.Replace(">= 2", ">= 1"), dialect: true);
        Fail("ZPH2002", Body + """
            static verified int Access(Span<int> data)
            {
                Span<int> window = Body(data);
                return window.Length;
            }
            """, dialect: true);
    }

    [Theory]
    [InlineData("static verified Span<int> F(Span<int> a) => a;")]
    [InlineData("static verified int F(Span<int> a) borrows a; => 1;")]
    [InlineData("static verified Span<int> F(Span<int> a) borrows a; borrows a; => a;")]
    [InlineData("static verified Span<int> F(Span<int> a) borrows a; modifies a; => a;")]
    [InlineData("static verified Span<int> F(Span<int> a) borrows default(Span<int>); => a;")]
    [InlineData("static verified Span<int> F(Span<int> a, ReadOnlySpan<int> b) borrows b; => a;")]
    [InlineData("static verified Span<int> F(Span<int> a, Span<byte> b) borrows b; => a;")]
    public void RequiresAnExactCompatibleInputView(string code) =>
        Fail("ZPH2014", code, dialect: true);

    [Fact]
    public void CanBorrowReadOnlyViewOfWritableSpanFromOrdinaryCSharp()
    {
        Pass("""
            [Verified, Pure]
            static ReadOnlySpan<int> View(Span<int> data)
            {
                Borrows(data);
                Ensures(Result<ReadOnlySpan<int>>().Length == data.Length);
                return data;
            }
            """, options: s_il);
    }

    [Fact]
    public void ProvesTheLocalViewAtEveryLoopBoundary()
    {
        Pass(Body + """
            [Total]
            static verified void Clear(Span<int> items)
                requires items.Length >= 2;
                modifies items[1..^1];
                ensures AllEqual(items[1..^1], 0);
            {
                Span<int> body = Body(items);
                for (int i = 0; i < body.Length; i++)
                    body[i] = 0;
            }
            """, dialect: true, s_il);
    }

    [Fact]
    public void ChecksTheFullExtentOfABorrowedSuffixWithASymbolicStart()
    {
        const string Method = """
            [Total]
            static verified void Fill(Span<int> items, int start, int count)
                requires start >= 0 && start <= items.Length;
                requires count >= 0 && count <= items.Length - start;
                modifies items[start..];
                ensures AllEqual(items.Slice(start, count), 42);
            {
                Span<int> part = items.Slice(start, count);
                for (int i = 0; i < part.Length; i++)
                    part[i] = 42;
            }
            """;
        Pass(Method, dialect: true, s_il);
    }

    [Fact]
    public void DetectsAnIncorrectReturnOffsetInTheAssembly()
    {
        static ZephyrCompilation Compile(string source) => ZephyrCompilation.Create([
            SourceDocument.Parse("body.zcs", "using System; using Zephyr; class C {" + source + "}")]);
        using var image = new MemoryStream();
        Assert.True(Compile(Body.Replace("Slice(1", "Slice(0")).Compilation.Emit(image).Success);
        VerificationResult result = new ZephyrVerifier().VerifyImage(Compile(Body), ImmutableArray.Create(image.ToArray()));
        Assert.False(result.Success);
        Assert.Equal("ZPH2014", Assert.Single(result.Diagnostics).Code);
        Assert.Empty(result.VerifiedImage);
    }

    [Fact]
    public void RequiresExplicitSupportForNativeSpanReturns()
    {
        var result = Check(Body, dialect: true, new VerificationOptions { NativeTarget = NativeTarget.MacOSArm64 });
        Assert.Equal("ZPH5001", Assert.Single(result.Diagnostics).Code);
        Assert.Null(result.NativeObject);
    }
}
