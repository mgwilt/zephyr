using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.Tests;

public sealed class LoopEliminationTests
{
    private static ZephyrCompilation Compile(string methods, OptimizationLevel level = OptimizationLevel.Release) =>
        ZephyrCompilation.Create([SourceDocument.Parse("Input.zcs",
            "using System; using Zephyr; using static Zephyr.Contract; public static class Input { " + methods + " }")],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: level, checkOverflow: true));

    private static void Equivalent(string before, string after, OptimizationLevel level = OptimizationLevel.Release)
    {
        VerificationResult result = new ZephyrVerifier().Compare(Compile(before, level), Compile(after, level));
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.Contains(Assert.Single(result.Methods).Obligations,
            check => check.Kind == "ZPH4002" && check.Layer == "comparison" && check.Description.Contains("exit", StringComparison.Ordinal));
    }

    private static VerificationDiagnostic Rejected(string before, string after, string code = "ZPH4002")
    {
        VerificationResult result = new ZephyrVerifier().Compare(Compile(before), Compile(after));
        Assert.False(result.Success);
        Assert.Empty(result.VerifiedImage);
        VerificationDiagnostic error = Assert.Single(result.Diagnostics);
        Assert.Equal(code, error.Code);
        return error;
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void MatchesAnEarlyReturnAndTheExhaustedLoopWithASearch(OptimizationLevel level)
    {
        const string Signature = "[Total, Pure, NoAlloc] static verified bool Clean(ReadOnlySpan<byte> input) ";
        const string Scan = Signature + """
            {
                foreach (byte b in input)
                {
                    invariant ForAll(input[..iteration()], item => item != 0 && item != 10);
                    if (b == 0 || b == 10) return false;
                }

                return true;
            }
            """;
        Equivalent(Scan, Signature + "=> !input.ContainsAny((byte)0, (byte)10);", level);
        var witness = Rejected(Scan, Signature + "=> !input.Contains((byte)0);").Counterexample!;
        Assert.Equal("false", witness["$source"]);
        Assert.Equal("true", witness["$cil"]);
    }

    [Fact]
    public void CannotSelectJustOneCompatibleLoopExit()
    {
        const string Signature = "[Total] static verified int Value(int n) requires n >= 0; ";
        const string Loop = Signature + """
            {
                int value = 4;
                while (n > 0)
                {
                    invariant n >= 0;
                    decreases n;
                    value = 7;
                    n--;
                }

                return value;
            }
            """;
        // The invariant admits both 4 and 7. Neither constant implements
        // every reachable return, even though the contract allows either.
        Rejected(Loop, Signature + "=> 4;");
        Rejected(Loop, Signature + "=> 7;");
        string constant = Loop.Replace("value = 7;", "value = 4;", StringComparison.Ordinal);
        Rejected(constant, Signature + "=> 4;");
        string precise = constant.Replace("invariant n >= 0;", "invariant n >= 0 && value == 4;", StringComparison.Ordinal);
        Equivalent(precise, Signature + "=> 4;");
    }

    [Fact]
    public void TracksPreLoopReturnsAndProducts()
    {
        const string Signature = "[Total] static verified (int Left, bool Ran) Drain(int n) ";
        const string Loop = Signature + """
            {
                if (n <= 0) return (n, false);
                while (n > 0)
                {
                    invariant n >= 0;
                    decreases n;
                    n--;
                }

                return (n, true);
            }
            """;
        Equivalent(Loop, Signature + "=> n <= 0 ? (n, false) : (0, true);");
        Rejected(Loop, Signature + "=> n <= 0 ? (0, false) : (0, true);");
        Rejected(Loop, Signature + "=> n <= 0 ? (n, false) : (0, false);");
    }

    [Fact]
    public void ComparesEveryObservableWriteEvenWhenTheResultIsVoid()
    {
        const string Signature = """
            [Total] static verified void Reset(Span<int> data, int n)
                requires data.Length > 0 && n >= 0;
                modifies data;
            """;
        const string Loop = Signature + """
            {
                while (n > 0)
                {
                    invariant n >= 0;
                    decreases n;
                    n--;
                }

                data[0] = n;
            }
            """;
        Equivalent(Loop, Signature + "{ data[0] = 0; }");
        var error = Rejected(Loop, Signature + "{ data[0] = 1; }");
        Assert.Equal("0", error.Counterexample!["$index"]);
    }

    [Fact]
    public void MatchesStoresInTheLoopOnlyWithinTheReviewedPrefix()
    {
        const string Signature = """
            [Total] static verified void Reset(Span<byte> data, int used)
                requires used >= 0 && used <= data.Length;
                modifies data[..used];
            """;
        const string Loop = Signature + """
            {
                for (int i = 0; i < used; i++)
                {
                    invariant AllEqual(data[..i], (byte)0);
                    data[i] = 0;
                }
            }
            """;
        Equivalent(Loop, Signature + "{ data[..used].Clear(); }");
        var error = Rejected(Loop, Signature + "{ if (used > 0) data[..(used - 1)].Clear(); }");
        Assert.Equal("data", error.Counterexample!["$buffer"]);
        Assert.Equal("0", error.Counterexample["$sourceElement"]);
    }

    [Fact]
    public void ComparesACopyWithAnInferredPrefixAndUnequalLengths()
    {
        const string Signature = """
            [Total] static verified void Copy(ReadOnlySpan<byte> input, Span<byte> output)
                requires input.Length <= output.Length && Disjoint(input, output);
                modifies output;
                ensures PrefixEquals(output, old(input));
                ensures UnchangedFrom(output, input.Length);
            """;
        const string Loop = Signature + """
            {
                for (int i = 0; i < input.Length; i++)
                {
                    output[i] = input[i];
                }
            }
            """;
        VerificationResult result = new ZephyrVerifier().Compare(Compile(Loop),
            Compile(Signature + "=> input.CopyTo(output);"), new() { IncludeQueries = true });
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        ProofObligation exit = Assert.Single(Assert.Single(result.Methods).Obligations,
            o => o.Layer == "comparison" && o.Kind == "ZPH4002" && o.Description.Contains("exit", StringComparison.Ordinal));

        // Independent re-parsing must still expose the linear relation
        // between the observed write and its source at the same index.
        using var context = new Microsoft.Z3.Context();
        var goal = Assert.Single(context.ParseSMTLIB2String(exit.Query!));
        var reduced = LinearArithmetic.Encode((Microsoft.Z3.BoolExpr)goal.Simplify());
        Assert.NotNull(reduced);
        using var solver = context.MkSolver();
        solver.Assert(reduced);
        Assert.Equal(Microsoft.Z3.Status.UNSATISFIABLE, solver.Check());
    }

    [Fact]
    public void ComparingAtTheFirstOutputStillDetectsWritesToASeparateBuffer()
    {
        const string Signature = """
            [Total] static verified void Commit(Span<byte> output, Span<byte> log, int steps, byte value)
                requires steps >= 0 && log.Length > 0 && output.Length > 0;
                requires Disjoint(log, output);
                modifies output;
                modifies log;
            """;
        const string Loop = Signature + """
            {
                for (int i = 0; i < steps; i++) { }
                output[0] = value;
                log[0] = value;
            }
            """;
        var error = Rejected(Loop, Signature + "{ output[0] = value; log[0] = (byte)(value ^ 1); }");
        Assert.Equal("log", error.Counterexample!["$buffer"]);
        Assert.Equal("0", error.Counterexample["$index"]);
    }

    [Fact]
    public void UsesTheActualSliceOffsetForBothTheProofAndWitness()
    {
        const string Signature = """
            [Total] static verified void Write(Span<byte> data, int start, int end)
                requires start > 0 && start <= end && end <= data.Length;
                modifies data[start..end];
            """;
        const string Loop = Signature + """
            {
                for (int i = start; i < end; i++)
                {
                    invariant start <= i && i <= end;
                    invariant AllEqual(data[start..i], (byte)42);
                    decreases end - i;
                    data[i] = 42;
                }
            }
            """;
        Equivalent(Loop, Signature + "=> data[start..end].Fill((byte)42);");
        var witness = Rejected(Loop, Signature + "=> data[start..end].Clear();").Counterexample!;
        Assert.Equal("data", witness["$buffer"]);
        Assert.NotEqual("0", witness["$index"]);
        Assert.Equal("42", witness["$sourceElement"]);
        Assert.Equal("0", witness["$cilElement"]);
    }

    [Fact]
    public void MatchesTheOriginAndLengthOfABorrowedResult()
    {
        const string Signature = """
            [Total, Pure] static verified ReadOnlySpan<byte> Tail(ReadOnlySpan<byte> data, int start)
                requires start >= 0 && start <= data.Length;
                borrows data[start..];
            """;
        const string Loop = Signature + """
            {
                int i = 0;
                while (i < start)
                {
                    invariant i >= 0 && i <= start;
                    decreases start - i;
                    i++;
                }

                return data[i..];
            }
            """;
        Equivalent(Loop, Signature + "=> data.Slice(start);");
    }

    [Fact]
    public void RequiresATerminationProofToChangeTheLoopStructure()
    {
        const string Method = "static verified int Value(int n) ";
        Rejected(Method + "{ while (n > 0) { n--; } return 1; }", Method + "=> 1;", "ZPH4001");
        Rejected(Method + "=> 1;", Method + "{ while (n > 0) { n--; } return 1; }", "ZPH4001");
    }
}
