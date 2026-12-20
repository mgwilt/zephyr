using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class CilRecordTests
{
    private const string Source = """
        namespace Rates;
        public readonly record struct Quote(int Price, int Limit);
        public static class Policy
        {
            public static verified int Cost(Quote input) ensures result == input.Price; => input.Price;
            public static verified Quote Make(int price, int cap) => new(price, cap);
        }
        """;

    private static readonly VerificationOptions s_il = new() { CheckIntermediateLanguage = true };

    private static ZephyrCompilation Compile(string input, OptimizationLevel optimization = OptimizationLevel.Release) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Records.zcs", input)],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: optimization));

    private static VerificationResult Verify(ZephyrCompilation input)
    {
        var result = new ZephyrVerifier().Verify(input, s_il);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return result;
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void MatchesShortAndLongEqualityBranchesAndExactStorage(OptimizationLevel optimization)
    {
        const string Code = """
            public enum Status : short { Empty = -1 }
            public readonly record struct Item(bool Run, char Grade, Status State, int Limit, byte Count, long Time, ulong Batch);
            public readonly record struct Id(uint Value);
            public static class Rules
            {
                public static verified Id Next(Id id) ensures result.Value == unchecked(id.Value + 1); => new(id.Value + 1);
                public static verified bool Same(Id x, Id y) ensures result == (x.Value == y.Value); => x == y;
                public static verified bool Different(Item x, Item y) ensures result == (x != y); => !x.Equals(y);
                public static verified Item Copy(Item input) ensures result == input;
                {
                    var (run, grade, state, limit, count, time, batch) = input;
                    return new(run, grade, state, limit, count, time, batch);
                }
            }
            """;
        Verify(Compile(Code, optimization));
    }

    [Fact]
    public void RecordLocalsParticipateInLoopInduction()
    {
        Verify(Compile("""
            using Zephyr;
            public readonly record struct Cursor(int Next, int Remaining);
            static class Scheduler
            {
                [Total, Pure, NoAlloc]
                static verified Cursor Walk(int size)
                    requires size >= 0;
                    ensures result == new Cursor(size, 0);
                {
                    Cursor current = new(0, size);
                    while (current.Remaining > 0)
                    {
                        invariant current.Next >= 0 && current.Next <= size;
                        invariant current.Remaining == size - current.Next;
                        decreases current.Remaining;
                        current = current with
                        {
                            Next = checked(current.Next + 1),
                            Remaining = current.Remaining - 1
                        };
                    }
                    return current;
                }
            }
            """));
    }

    [Theory]
    [InlineData(".ctor", 1, 0x03, 0x04)]
    [InlineData("get_Price", 2, 0x01, 0x02)]
    [InlineData("set_Price", 3, 0x01, 0x02)]
    [InlineData("Deconstruct", 0, 0x03, 0x04)]
    [InlineData("op_Equality", 2, 0x03, 0x02)]
    [InlineData("op_Inequality", 7, 0x16, 0x17)]
    [InlineData("Equals", 22, 0x2c, 0x2d)]
    [InlineData("Equals", 13, 0x01, 0x02)]
    [InlineData("Equals", 0, 0x28, 0x6f)]
    public void RejectsAChangedSynthesizedBodyEvenWhenTheKernelIsUnchanged(
        string member, int offset, int expected, int replacement)
    {
        ZephyrCompilation baseline = Compile(Source);
        byte[] bytes = Verify(baseline).VerifiedImage.ToArray();
        using var pe = new PEReader(new MemoryStream(bytes));
        MetadataReader reader = pe.GetMetadataReader();
        MethodDefinition method = reader.MethodDefinitions.Select(reader.GetMethodDefinition)
            .Single(m => reader.GetString(m.Name) == member &&
                (member != "Equals" || reader.GetBlobBytes(m.Signature)[3] == (byte)SignatureTypeKind.ValueType));
        int rva = method.RelativeVirtualAddress;
        var section = pe.PEHeaders.SectionHeaders.Single(s => rva >= s.VirtualAddress && rva < s.VirtualAddress + s.SizeOfRawData);
        int start = section.PointerToRawData + rva - section.VirtualAddress;
        byte[] il = pe.GetMethodBody(rva).GetILBytes()!;
        int header = bytes.AsSpan(start, il.Length + 12).IndexOf(il);
        Assert.True(header is 1 or 12);
        Assert.Equal(expected, il[offset]);
        bytes[start + header + offset] = (byte)replacement;
        AssertInvalid(baseline, ImmutableArray.Create(bytes));
    }

    [Theory]
    [InlineData("readonly record struct Quote", "record struct Quote")]
    [InlineData("int Price, int Limit", "int Limit, int Price")]
    [InlineData("int Price, int Limit", "int Price, long Limit")]
    [InlineData("Quote(int Price, int Limit);", "Quote(int Price, int Limit) { public int Extra { get; } }")]
    [InlineData("Quote(int Price, int Limit);", "Quote(int Price, int Limit) { public int Price => Limit; }")]
    public void RejectsIncompatibleRecordStorageOrProperties(string oldText, string newText)
    {
        var source = Compile(Source);
        using var stream = new MemoryStream();
        var emission = Compile(Source.Replace(oldText, newText)).Compilation.Emit(stream);
        Assert.True(emission.Success, string.Join(Environment.NewLine, emission.Diagnostics));
        AssertInvalid(source, ImmutableArray.Create(stream.ToArray()));
    }

    [Fact]
    public void ARecordCannotBeReplacedByAnotherRecordOrTupleWithIdenticalLayout()
    {
        var original = Compile(Source);
        foreach (string replacement in new[] { "Offer", "(int Price, int Limit)" })
        {
            string changed = Source.Replace("public static class", "public readonly record struct Offer(int Price, int Limit); public static class")
                .Replace("Cost(Quote", "Cost(" + replacement);
            AssertInvalid(original, Verify(Compile(changed)).VerifiedImage);
        }
    }

    [Fact]
    public void ComparesFieldsThatDoNotAppearInAClause()
    {
        var change = new ZephyrVerifier().Compare(Compile(Source), Compile(Source.Replace("new(price, cap)", "new(price, 0)")));
        var issue = Assert.Single(change.Diagnostics);
        Assert.Equal("ZPH4002", issue.Code);
        Assert.NotEqual("0", issue.Counterexample!["$source.Limit"]);
        Assert.Equal("0", issue.Counterexample["$cil.Limit"]);
    }

    private static void AssertInvalid(ZephyrCompilation source, ImmutableArray<byte> candidate)
    {
        var result = new ZephyrVerifier().VerifyImage(source, candidate);
        Assert.False(result.Success);
        Assert.All(result.Diagnostics, issue => Assert.Equal("ZPH4001", issue.Code));
        Assert.Empty(result.VerifiedImage);
    }
}
