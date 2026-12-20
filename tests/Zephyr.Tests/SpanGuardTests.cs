using System;
using System.Linq;
using System.Reflection;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class SpanGuardTests : VerificationTest
{
    private static readonly VerificationOptions s_options = new()
    {
        NativeTarget = NativeTarget.LinuxX64,
        NativeLibraryName = "guard"
    };

    [Fact]
    public void BothBoundariesProveTheOriginalPredicatesAndKeepTheKernelAllocationFree()
    {
        var result = Pass("""
            [Total, Pure, NoAlloc, CheckedEntryPoint]
            private static verified int Only(ReadOnlySpan<byte> data, byte third)
                requires forall(x in data => x == 1 || 2 == x || x == third);
                => data.Length;

            [Total, Pure, NoAlloc, CheckedEntryPoint]
            private static verified int Forbid(Span<int> data, int key)
                requires ForAll(data, x => x != -1 && x != key);
                => data.Length;

            [Total, Pure, NoAlloc, CheckedEntryPoint]
            private static verified int One(ReadOnlySpan<long> data)
                requires exists(x in data => x == long.MinValue);
                => data.Length;

            [Total, Pure, NoAlloc, CheckedEntryPoint]
            private static verified int Nonempty(ReadOnlySpan<ulong> data)
                requires Exists(data, x => x != 0 && x != ulong.MaxValue);
                => data.Length;

            [Total, Pure, NoAlloc, CheckedEntryPoint]
            private static verified int Uniform(ReadOnlySpan<short> data, short key)
                requires AllEqual(data, key);
                => data.Length;

            [Total, Pure, NoAlloc, CheckedEntryPoint]
            private static verified int Token(ReadOnlySpan<char> data)
                requires data.Length > 0;
                requires forall(c in data[1..] => '0' <= c && c <= '9');
                => data.Length;
            """, true, s_options);
        Assert.All(result.Methods, m =>
        {
            Assert.Contains(m.Obligations, o => o.Layer == "guard" && o.Kind == "ZPH4003");
            Assert.Contains(m.Obligations, o => o.Layer == "binding" && o.Kind == "ZPH5008");
        });
        string binding = result.NativeObject!.ManagedBindings!;
        Assert.DoesNotContain("ForAll", binding);
        Assert.Contains("ContainsAnyExcept<byte>", binding);
        Assert.Contains("ContainsAnyExceptInRange<char>", binding);
        var type = Assembly.Load(result.VerifiedImage.ToArray()).GetType("Subject", throwOnError: true)!;
        var only = type.GetMethod("OnlyChecked")!.CreateDelegate<Func<ReadOnlySpan<byte>, byte, int>>();
        Assert.Equal(0, only([], 0));
        Assert.Equal(3, only([2, 1, 255], 255));
        Assert.Throws<ArgumentException>(() => only([1, 2, 0], 255));
        var forbid = type.GetMethod("ForbidChecked")!.CreateDelegate<Func<Span<int>, int, int>>();
        Assert.Equal(2, forbid([int.MinValue, 3], 5));
        Assert.Throws<ArgumentException>(() => forbid([-1, 0], 5));
        Assert.Throws<ArgumentException>(() => forbid([0, 5], 5));
        var one = type.GetMethod("OneChecked")!.CreateDelegate<Func<ReadOnlySpan<long>, int>>();
        Assert.Equal(2, one([0, long.MinValue]));
        Assert.Throws<ArgumentException>(() => one([]));
        var nonempty = type.GetMethod("NonemptyChecked")!.CreateDelegate<Func<ReadOnlySpan<ulong>, int>>();
        Assert.Equal(1, nonempty([1]));
        Assert.Throws<ArgumentException>(() => nonempty([0, ulong.MaxValue]));
        var uniform = type.GetMethod("UniformChecked")!.CreateDelegate<Func<ReadOnlySpan<short>, short, int>>();
        Assert.Equal(2, uniform([-3, -3], -3));
        Assert.Throws<ArgumentException>(() => uniform([-3, 3], -3));
        var token = type.GetMethod("TokenChecked")!.CreateDelegate<Func<ReadOnlySpan<char>, int>>();
        Assert.Equal(3, token("Z09"));
        Assert.Throws<ArgumentException>(() => token(""));
        Assert.Throws<ArgumentException>(() => token("Z0:"));
    }

    [Theory]
    [InlineData("forall(x in data => low <= x && x <= high)", true, false)]
    [InlineData("exists(x in data => x <= high && x >= low)", false, false)]
    [InlineData("forall(x in data => low > x || high < x)", true, true)]
    [InlineData("exists(x in data => x > high || x < low)", false, true)]
    public void RangesHandleEmptyReversedAndEqualBounds(string predicate, bool all, bool outside)
    {
        var result = Pass($$"""
            [Total, Pure, NoAlloc, CheckedEntryPoint]
            private static verified int Test(ReadOnlySpan<int> data, int low, int high)
                requires {{predicate}};
                => data.Length;
            """, true, s_options);
        var type = Assembly.Load(result.VerifiedImage.ToArray()).GetType("Subject", throwOnError: true)!;
        var check = type.GetMethod("TestChecked")!.CreateDelegate<Func<ReadOnlySpan<int>, int, int, int>>();
        int[][] inputs = [[], [0], [-1, 0, 1], [int.MinValue, int.MaxValue]];
        foreach (int[] data in inputs)
        {
            foreach ((int low, int high) in new[] { (1, -1), (0, 0), (-1, 1), (int.MinValue, int.MaxValue) })
            {
                bool Match(int value) => (low <= value && value <= high) != outside;
                if (all ? data.All(Match) : data.Any(Match))
                {
                    Assert.Equal(data.Length, check(data, low, high));
                }
                else
                {
                    Assert.Throws<ArgumentException>(() => check(data, low, high));
                }
            }
        }
    }

    [Theory]
    [InlineData("ForAll(data, (i, x) => i != 0 || x == 0)")]
    [InlineData("ForAll(data, x => x == key)")]
    [InlineData("ForAll(data, x => (sbyte)x == 0)")]
    [InlineData("ForAll(data, x => x == 0 || x == 1 || x == 2 || x == 3)")]
    [InlineData("ForAll(data, x => x == 0 && x == 1)")]
    [InlineData("ForAll(data, x => x == 0 || x == 256)")]
    [InlineData("ForAll(data, x => x == (byte)(key & 255))")]
    public void RejectsPredicatesThatWouldNeedADifferentRuntimeCheck(string predicate)
    {
        string method = $$"""
            private static verified int Test(ReadOnlySpan<byte> data, int key)
                requires {{predicate}};
                => data.Length;
            """;
        Fail("ZPH0005", "[CheckedEntryPoint] " + method, true);
        var native = Check(method, true, s_options);
        Assert.False(native.Success);
        Assert.Null(native.NativeObject);
        Assert.Contains(native.Diagnostics, diagnostic => diagnostic.Code == "ZPH5004");
    }
}
