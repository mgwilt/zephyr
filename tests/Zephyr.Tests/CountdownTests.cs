using System;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class CountdownTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    private const string Finish = """
        [Total, Pure, NoAlloc]
        static verified int Finish(int start)
            ensures result == (start < 0 ? start : -1);
        {
            int current = start;
            for (int i = start; i >= 0; --i)
            {
                invariant current == i;
                current--;
            }

            return current;
        }
        """;

    private const string Prepend = """
        [Total, NoAlloc]
        static verified int Prepend(Span<byte> queue, int used, byte worker)
            requires used >= 0 && used < queue.Length;
            modifies queue[..(used + 1)];
            ensures result == used + 1 && queue[0] == worker;
            ensures PrefixEquals(queue[1..], old(queue[..used]));
            ensures UnchangedFrom(queue, result);
        {
            ReadOnlySpan<byte> source = queue[..used];
            Span<byte> target = queue[1..];
            for (int i = used - 1; i >= 0; i--)
                target[i] = source[i];
            queue[0] = worker;
            return used + 1;
        }
        """;

    private const string Last = """
        [Total, Pure, NoAlloc]
        static verified int Last(ReadOnlySpan<short> events, short key)
            ensures result >= -1 && result < events.Length;
            ensures result == -1 || events[result] == key;
            ensures ForAll(result + 1, events.Length, events, (i, items) => items[i] != key);
        {
            for (int i = events.Length - 1; i >= 0; i--)
                if (events[i] == key) return i;
            return -1;
        }
        """;

    [Theory]
    [InlineData("i >= 0", "--i")]
    [InlineData("i > -1", "i--")]
    [InlineData("i >= 0", "i -= 1")]
    [InlineData("i >= 0", "i = i - 1")]
    public void IncludesNegativeStartsAndTheFullInt32Countdown(string guard, string update)
    {
        // Int32.MaxValue through zero takes 2^31 iterations.
        string source = Finish.Replace("i >= 0", guard, StringComparison.Ordinal).Replace("--i", update, StringComparison.Ordinal);
        VerificationResult result = Pass(source, dialect: true, s_il);
        AssertProved(result, "ZPH2010", "decrease");
    }

    [Theory]
    [InlineData("i > 0", "i--")]
    [InlineData("i >= 1", "--i")]
    [InlineData("i > 0", "i -= 1")]
    public void CoversTheWholeExclusiveSuffixAndPreservesTheTail(string guard, string update)
    {
        string source = $$"""
            [Total, NoAlloc]
            static verified void Fill(Span<byte> data, int count)
                requires count >= 0 && count <= data.Length;
                modifies data;
                ensures AllEqual(data[..count], (byte)42);
                ensures UnchangedFrom(data, count);
            {
                for (int i = count; {{guard}}; {{update}})
                    data[i - 1] = 42;
            }
            """;
        var result = Pass(source, dialect: true, s_il);
        AssertInductive(result, "uniform suffix");
        AssertInductive(result, "unchanged suffix");
        Fail("ZPH2005", source.Replace("data[i - 1]", "data[i]", StringComparison.Ordinal), dialect: true);
    }

    [Fact]
    public void CapturesTheInitializerValueOnlyOnce()
    {
        Pass("""
            [Total, Pure]
            static verified int Drain(int n)
                requires n >= 0;
                ensures result == 0;
            {
                int remaining = n;
                for (int i = n; i > 0; --i)
                {
                    invariant remaining == i;
                    n = -1;
                    remaining--;
                }
                return remaining;
            }
            """, dialect: true, s_il);
    }

    [Fact]
    public void ChecksTheActualBackEdgeAfterContinue()
    {
        const string Method = """
            [Total] static verified void Count(int n)
                requires n > 0 && n < int.MaxValue;
            {
                for (int i = n; i > 0; i--)
                {
                    if (i == 2)
                    {
                        i++;
                        continue;
                    }
                }
            }
            """;
        Fail("ZPH2010", Method, dialect: true);
        Pass(Method.Replace("i++;", "", StringComparison.Ordinal), dialect: true, s_il);
    }

    [Theory]
    [InlineData("i > 0", "i += 1")]
    [InlineData("i > 0", "i -= 2")]
    [InlineData("i >= 0", "n--")]
    [InlineData("i >= -2", "i--")]
    [InlineData("i > 0", "i = n - 1")]
    public void RefusesToInventProgressForAnotherCounterOrStride(string guard, string update)
    {
        string source = $$"""
            [Total] static verified void Count(int n)
            {
                for (int i = n; {{guard}}; {{update}}) { }
            }
            """;
        Fail("ZPH2010", source, dialect: true);
    }

    [Fact]
    public void AcceptsAnOverlappingMoveOnlyInTheSafeDirection()
    {
        var result = Pass(Prepend, dialect: true, s_il);
        AssertInductive(result, "copied suffix");
        AssertInductive(result, "unchanged source prefix");
        string forward = Prepend.Replace("i = used - 1; i >= 0; i--", "i = 0; i < used; i++", StringComparison.Ordinal);
        Fail("ZPH2009", forward, dialect: true);
        string skipped = Prepend.Replace("i >= 0;", "i > 0;", StringComparison.Ordinal);
        Fail("ZPH2001", skipped, dialect: true);
    }

    [Fact]
    public void RejectsAReverseMoveThatDestroysTheNextInput()
    {
        const string Left = """
            [Total] static verified void Shift(Span<byte> data)
                requires data.Length >= 3;
                modifies data;
                ensures PrefixEquals(data, old(data[1..]));
            {
                ReadOnlySpan<byte> input = data[1..];
                for (int i = input.Length - 1; i >= 0; --i)
                    data[i] = input[i];
            }
            """;
        var error = Fail("ZPH2009", Left, dialect: true);
        Assert.Contains("unchanged source prefix", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TracksLaterMatchesAtEarlyReturnsAndAtExhaustion()
    {
        AssertInductive(Pass(Last, dialect: true, s_il), "absence of later matches");
        string exclusive = Last.Replace("i = events.Length - 1; i >= 0", "i = events.Length; i > 0", StringComparison.Ordinal)
            .Replace("events[i] == key) return i;", "key == events[i - 1]) return i - 1;", StringComparison.Ordinal);
        AssertInductive(Pass(exclusive, dialect: true, s_il), "absence of later matches");
        Fail("ZPH2001", Last.Replace("return i;", "return -1;", StringComparison.Ordinal), dialect: true);
    }

    [Fact]
    public void MarksOnlyTheInitializedSuffixOfAStackBuffer()
    {
        const string Method = """
            [Total, NoAlloc] static verified int Read(int index)
                requires index >= 0 && index < 16;
            {
                Span<int> data = stackalloc int[16];
                for (int i = 15; i >= 0; i--)
                    data[i] = 7;
                return data[index];
            }
            """;
        AssertInductive(Pass(Method, dialect: true, s_il), "initialized suffix");
        var error = Fail("ZPH2015", Method.Replace("15;", "14;", StringComparison.Ordinal), dialect: true);
        Assert.Equal("15", error.Counterexample!["index"]);
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void ChecksTheReverseTransferAndSearchInBothMachineDecoders(NativeTarget target)
    {
        var result = Pass(Prepend + Last, dialect: true, new VerificationOptions { NativeTarget = target });
        Assert.Equal(2, result.NativeObject!.Symbols.Length);
        Assert.All(result.Methods, method =>
            Assert.Contains(method.Obligations, o => o.Layer == (target == NativeTarget.LinuxX64 ? "x64" : "arm64")));
    }

    private static void AssertProved(VerificationResult result, string kind, string fragment) =>
        Assert.Contains(Assert.Single(result.Methods).Obligations,
            o => o.Kind == kind && o.Outcome == "unsat" && o.Description.Contains(fragment, StringComparison.Ordinal));

    private static void AssertInductive(VerificationResult result, string description)
    {
        AssertProved(result, "ZPH2009", description + " invariant may fail before the first iteration");
        AssertProved(result, "ZPH2009", description + " invariant may fail after an iteration");
    }
}
