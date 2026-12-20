using System;
using System.Linq;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class InferenceTests : VerificationTest
{
    private const string Copy = """
        [Total, NoAlloc]
        static verified void Copy(ReadOnlySpan<byte> src, Span<byte> dst)
            requires src.Length <= dst.Length;
            requires Disjoint(src, dst);
            modifies dst;
            ensures PrefixEquals(dst, old(src));
            ensures UnchangedFrom(dst, src.Length);
        {
            for (int i = 0; i < src.Length; i++)
                dst[i] = src[i];
        }
        """;

    [Fact]
    public void InfersCopyAndFrameAndRecordsBothProofPhases()
    {
        var result = Pass(Copy, dialect: true, options: new VerificationOptions { IncludeQueries = true });
        var obligations = result.Methods.Single().Obligations;
        foreach (string property in new[] { "inferred copied prefix", "inferred unchanged suffix" })
        {
            var proofs = obligations.Where(o => o.Description.Contains(property, StringComparison.Ordinal)).ToArray();
            Assert.Equal(2, proofs.Length);
            Assert.Contains("before the first iteration", proofs[0].Description);
            Assert.Contains("after an iteration", proofs[1].Description);
            Assert.All(proofs, proof =>
            {
                Assert.Equal("unsat", proof.Outcome);
                Assert.NotEmpty(proof.Query!);
            });
        }
    }

    [Fact]
    public void RejectsCopyWhenEarlierWritesMayChangeLaterReads()
    {
        var error = Fail("ZPH2009", Copy.Replace("requires Disjoint(src, dst);", ""), dialect: true);
        Assert.Contains("inferred copied prefix", error.Message);
        var witness = error.Counterexample!;
        Assert.Equal("2", witness["src.Length"]);
        Assert.Equal("1", witness["dst.Start"]);
        Assert.Equal("1", witness["$index"]);
        Assert.Equal(witness["src[1]"], witness["$left"]);
        Assert.Equal(witness["src[0]"], witness["$right"]);
        Assert.NotEqual(witness["$left"], witness["$right"]);
    }

    [Fact]
    public void ComparesWithLoopEntryRatherThanAssumingMethodEntry()
    {
        Fail("ZPH2001", Copy.Replace("for (int", "if (dst.Length != 0) dst[0] = 1; for (int"), dialect: true);
    }

    [Fact]
    public void InfersUniformPrefixFromStableParameter()
    {
        const string fill = """
            static verified void Fill(Span<int> data, int count, int replacement)
                requires count >= 0 && count <= data.Length;
                modifies data;
                ensures AllEqual(data[..count], replacement);
                ensures UnchangedFrom(data, count);
            {
                for (int i = 0; i < count; i++)
                {
                    data[i] = replacement;
                }
            }
            """;
        Pass(fill, dialect: true);
        var witness = Fail("ZPH2001", fill.Replace("data[i] = replacement", "data[i] = 42"), dialect: true).Counterexample!;
        Assert.Equal("1", witness["data.Length"]);
        Assert.Equal("1", witness["count"]);
        Assert.Equal("0", witness["$index"]);
        Assert.Equal("42", witness["$value"]);
        Assert.NotEqual("42", witness["replacement"]);
    }

    [Theory]
    [InlineData("key == values[i]")]
    [InlineData("values[i] == key")]
    public void ProvesFirstMatchOrAbsence(string comparison)
    {
        string find = $$"""
            [Verified, Total] static int Find(int[] values, int key)
            {
                Requires(values != null);
                Ensures(Result<int>() == -1 || Result<int>() >= 0 && Result<int>() < values.Length && values[Result<int>()] == key);
                Ensures(ForAll(0, Result<int>() >= 0 ? Result<int>() : values.Length, j => values[j] != key));
                for (int i = 0; i < values.Length; i++)
                {
                    if ({{comparison}}) return i;
                }
                return -1;
            }
            """;
        Pass(find);
        Fail("ZPH2001", find.Replace("return i;", "return i + 1;"));
    }

    [Fact]
    public void InfersTheTransformOverTheCompletedPrefixAndPreservesTheRest()
    {
        const string code = """
            [NoAlloc, Total]
            static verified void Flatten(Span<byte> data)
                modifies data;
                ensures ForAll(old(data), data, (before, after) => after == (before < 32 ? 32 : before));
            {
                for (int i = 0; i < data.Length; i++)
                    data[i] = data[i] < 32 ? (byte)32 : data[i];
            }
            """;
        VerificationResult result = Pass(code, dialect: true, new VerificationOptions { CheckIntermediateLanguage = true });
        var obligations = result.Methods.Single().Obligations;
        Assert.Equal(2, obligations.Count(o => o.Description.Contains("inferred transformed prefix", StringComparison.Ordinal)));
        Assert.Equal(2, obligations.Count(o => o.Description.Contains("inferred unchanged suffix", StringComparison.Ordinal)));
        var error = Fail("ZPH2009", code.Replace("data[i] < 32", "data[i] < 31"), dialect: true);
        Assert.Equal("31", error.Counterexample!["$left"]);
        Assert.Equal("31", error.Counterexample["$right"]);
        Assert.Equal("0", error.Counterexample["$index"]);
        Assert.Equal("1", error.Counterexample["data.Length"]);
        Fail("ZPH2009", code.Replace("for (int", "if (data.Length > 0) data[0] = 33; for (int"), dialect: true);
    }

    [Fact]
    public void ProvesWideningTransformAcrossTwoViews()
    {
        const string code = """
            static verified void Widen(Span<int> output, ReadOnlySpan<short> input)
                requires output.Length == input.Length;
                modifies output;
                ensures ForAll(output, old(input), (after, before) => after == before);
            {
                for (int i = 0; i < input.Length; i++)
                    output[i] = input[i];
            }
            """;
        Pass(code, dialect: true);
        Fail("ZPH2009", code.Replace("= input[i];", "= (ushort)input[i];"), dialect: true);
    }

    [Fact]
    public void InfersAnIndexedTransformWithoutAnInputView()
    {
        Pass("""
            static verified void Number(Span<int> items)
                modifies items;
                ensures ForAll(items, (i, value) => value == i + 1);
            {
                for (int i = 0; i < items.Length; i++)
                    items[i] = i + 1;
            }
            """, dialect: true);
    }

    [Fact]
    public void AllowsNegativeUpperLimitsForZeroIterations()
    {
        Pass("""
            [Total] static verified void Skip(int count)
            {
                for (int i = 0; i < count; i++) { assert i >= 0; }
            }
            """, dialect: true);
    }
}
