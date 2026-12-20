using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class NestedLoopTests() : NativeVerificationTest(NativeTarget.LinuxX64)
{
    private const string Work = """
        public static class Pipeline
        {
            public static verified int Run(int rows, int columns, bool enabled)
            {
                int count = 0;
                if (enabled)
                {
                    for (int i = 0; i < rows; i++)
                    {
                        for (int j = 0; j < columns; j++)
                        {
                            count += 2;
                        }
                        count += 3;
                    }
                }
                return count;
            }
        }
        """;

    private static ZephyrCompilation Compile(string source) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Nested.zcs", source)]);

    private static ImmutableArray<byte> Emit(string source)
    {
        using var stream = new MemoryStream();
        Assert.True(Compile(source).Compilation.Emit(stream).Success);
        return ImmutableArray.Create(stream.ToArray());
    }

    [Theory]
    [InlineData("if (enabled)", "if (!enabled)")]
    [InlineData("i < rows", "i <= rows")]
    [InlineData("i++", "i += 2")]
    [InlineData("int j = 0", "int j = 1")]
    [InlineData("j < columns", "j <= columns")]
    [InlineData("j++", "j += 2")]
    [InlineData("count += 2", "count += 1")]
    [InlineData("count += 3", "count -= 3")]
    [InlineData("return count", "return count + 1")]
    public void EveryCompiledTransitionMustMatchItsOwnSourceSegment(string original, string replacement)
    {
        var verifier = new ZephyrVerifier();
        ZephyrCompilation source = Compile(Work);
        VerificationResult baseline = verifier.VerifyImage(source, Emit(Work));
        Assert.True(baseline.Success, string.Join(Environment.NewLine, baseline.Diagnostics));
        VerificationResult failure = verifier.VerifyImage(source, Emit(Work.Replace(original, replacement)));
        Assert.Equal("ZPH4002", Assert.Single(failure.Diagnostics).Code);
        Assert.Empty(failure.VerifiedImage);
    }

    [Theory]
    [InlineData("count += 2", "count += 1")]
    [InlineData("count += 3", "count += 4")]
    [InlineData("j++", "j += 2")]
    public void DecoderChecksTheInnerBackEdgeAndTheTransferToTheOuterLoop(string original, string replacement)
    {
        WithVerifiedSource(Work, verifier =>
        {
            verifier.VerifyX64(Bytes(Work));
            VerificationFailure failure = Assert.Throws<VerificationFailure>(() =>
                verifier.VerifyX64(Bytes(Work.Replace(original, replacement))));
            Assert.Equal("ZPH5002", failure.Code);
            Assert.Contains("after an iteration", failure.Message);
        });

        static ImmutableArray<byte> Bytes(string code)
        {
            VerificationResult result = new ZephyrVerifier().Verify(Compile(code),
                new VerificationOptions { NativeTarget = NativeTarget.LinuxX64 });
            Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
            NativeSymbol symbol = Assert.Single(result.NativeObject!.Symbols);
            return [.. result.NativeObject.Image.AsSpan(symbol.Offset, symbol.Size)];
        }
    }

    [Theory]
    [InlineData(NativeTarget.LinuxArm64)]
    [InlineData(NativeTarget.MacOSArm64)]
    [InlineData(NativeTarget.LinuxX64)]
    public void ProvesExactTotalsAcrossThreeLevels(NativeTarget target)
    {
        VerificationResult result = Pass("""
            [Total]
            static verified int Size(int rows)
                requires rows >= 0 && rows <= 100000;
                ensures result == 6 * rows;
            {
                int count = 0;
                for (int i = 0; i < rows; i++)
                {
                    invariant count == 6 * i;
                    for (int j = 0; j < 2; j++)
                    {
                        invariant count == 6 * i + 3 * j;
                        for (int k = 0; k < 3; k++)
                        {
                            invariant count == 6 * i + 3 * j + k;
                            count++;
                        }
                    }
                }
                return count;
            }
            """, dialect: true, new VerificationOptions { NativeTarget = target });
        var obligations = Assert.Single(result.Methods).Obligations;
        Assert.Equal(3, obligations.Count(o => o.Kind == "ZPH4002" && o.Description.Contains("at loop entry")));
        Assert.Equal(3, obligations.Count(o => o.Kind == "ZPH5002" && o.Description.Contains("after an iteration")));
    }

    [Fact]
    public void HandlesConditionalInnerLoopsWithContinueAndBreak() =>
        Pass("""
            static verified int Score(int rows, int columns, bool active)
            {
                int score = 0;
                for (int i = 0; i < rows; i++)
                {
                    if (i == 0) continue;
                    if (active)
                    {
                        for (int j = 0; j < columns; j++)
                        {
                            if (j == i) break;
                            score++;
                        }
                    }
                    score--;
                }
                return score;
            }
            """, dialect: true, new VerificationOptions { NativeTarget = NativeTarget.LinuxArm64 });

    [Fact]
    public void PreservesTheOuterIndexWhenTheInnerForeachEnds() =>
        Pass("""
            [Total]
            static verified bool Shared(ReadOnlySpan<byte> ids, ReadOnlySpan<byte> blocked)
                ensures !result || ids.Length != 0 && blocked.Length != 0;
            {
                foreach (byte id in ids)
                {
                    ghost int row = iteration();
                    foreach (byte tag in blocked)
                    {
                        if (id == tag) return true;
                    }
                    assert iteration() == row;
                }
                return false;
            }
            """, dialect: true, new VerificationOptions { NativeTarget = NativeTarget.LinuxX64 });

    [Fact]
    public void ProvesNestedLoopsCarryOuterStorageWrites() =>
        Pass("""
            [Total]
            static verified void Fill(exclusive Span<byte> tags, int rounds)
                requires rounds >= 1;
                modifies tags;
                ensures AllEqual(tags, (byte)1);
            {
                for (int i = 0; i < rounds; i++)
                {
                    invariant i == 0 || AllEqual(tags, (byte)1);
                    for (int j = 0; j < tags.Length; j++)
                    {
                        invariant AllEqual(tags[..j], (byte)1);
                        tags[j] = 1;
                    }
                }
            }
            """, dialect: true, new VerificationOptions { NativeTarget = NativeTarget.LinuxX64 });
}
