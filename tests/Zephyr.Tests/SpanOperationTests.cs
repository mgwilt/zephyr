using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class SpanOperationTests : VerificationTest
{
    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    [Theory]
    [InlineData("sbyte", "-5")]
    [InlineData("uint", "uint.MaxValue")]
    [InlineData("long", "long.MinValue")]
    [InlineData("char", "'文'")]
    [InlineData("ulong", "ulong.MaxValue")]
    public void FillsAndClearsAtTheDeclaredWidth(string type, string value)
    {
        Pass($$"""
            static verified void Set(Span<{{type}}> data)
                modifies data;
                ensures AllEqual(data, ({{type}}){{value}});
                => data.Fill(({{type}}){{value}});
            static verified void Reset(Span<{{type}}> data)
                modifies data;
                ensures AllEqual(data, ({{type}})0);
                => data.Clear();
            """, dialect: true, s_il);
    }

    [Fact]
    public void CopyReadsTheOldStoreIncludingWhenTheViewsOverlap()
    {
        Pass("""
            [Total, NoAlloc]
            static verified void Prepend(Span<int> queue, int id)
                requires queue.Length > 0;
                modifies queue;
                ensures queue[0] == id;
                ensures PrefixEquals(queue[1..], old(queue[..^1]));
            {
                queue[..^1].CopyTo(queue[1..]);
                queue[0] = id;
            }
            """, dialect: true, s_il);
    }

    [Fact]
    public void OnlyTheCopiedPrefixNeedsWritePermission()
    {
        Pass("""
            static verified void Stage(ReadOnlySpan<byte> input, Span<byte> output)
                requires output.Length >= input.Length;
                modifies output[..input.Length];
                ensures PrefixEquals(output, old(input));
                ensures UnchangedFrom(output, input.Length);
                => input.CopyTo(output);
            """, dialect: true, s_il);
    }

    [Fact]
    public void FailingTryCopyDoesNotNeedWritePermission()
    {
        Pass("""
            [Pure, NoAlloc, Total]
            static verified bool TryShort(ReadOnlySpan<int> input, Span<int> output)
                requires input.Length > output.Length;
                ensures !result && UnchangedFrom(output, 0);
                => input.TryCopyTo(output);
            """, dialect: true, s_il);
    }

    [Fact]
    public void BranchesOnTryCopyAndPreservesAnUntouchedTail()
    {
        Pass("""
            static verified int Stage(ReadOnlySpan<byte> input, Span<byte> output)
                modifies output;
                ensures result == (input.Length > output.Length ? 0 : input.Length);
                ensures UnchangedFrom(output, result);
            {
                if (!input.TryCopyTo(output))
                {
                    return 0;
                }

                return input.Length;
            }
            """, dialect: true, s_il);
    }

    [Theory]
    [InlineData("source.CopyTo(output);", "ZPH2005")]
    [InlineData("source.TryCopyTo(output);", "ZPH2011")]
    [InlineData("output.Fill(1);", "ZPH2011")]
    [InlineData("output.Clear();", "ZPH2011")]
    public void RejectsAnInsufficientDestinationOrPermission(string body, string code)
    {
        Fail(code, $$"""
            static verified void F(ReadOnlySpan<byte> source, Span<byte> output)
                requires output.Length > 0;
                modifies output[1..];
            {
                {{body}}
            }
            """, dialect: true);
    }

    [Theory]
    [InlineData("requires source.TryCopyTo(output);", "return true;")]
    [InlineData("ensures source.TryCopyTo(output);", "return true;")]
    [InlineData("", "return ready && source.TryCopyTo(output);")]
    [InlineData("", "return ready ? source.TryCopyTo(output) : false;")]
    public void DoesNotEraseASideEffect(string clause, string body)
    {
        Fail("ZPH1002", $$"""
            static verified bool F(ReadOnlySpan<byte> source, Span<byte> output, bool ready)
                modifies output;
                {{clause}}
            {
                {{body}}
            }
            """, dialect: true);
    }

    [Fact]
    public void LoopHavocIncludesBulkWrites()
    {
        Fail("ZPH2001", """
            static verified void F(Span<byte> output, int count)
                requires output.Length == 1 && output[0] == 1;
                modifies output;
                ensures output[0] == 1;
            {
                for (int i = 0; i < count; i++)
                {
                    output.Clear();
                }
            }
            """, dialect: true);
    }
}
