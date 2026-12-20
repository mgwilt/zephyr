using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.Tests;

public abstract class NativeVerificationTest(NativeTarget target) : VerificationTest
{
    private protected static ImmutableArray<uint> Arm64Words(string method)
    {
        byte[] body = EmitBody(method, NativeTarget.LinuxArm64);
        return [.. Enumerable.Range(0, body.Length / 4).Select(i =>
            BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(i * 4)))];
    }

    private protected static byte[] EmitBody(string method, NativeTarget target)
    {
        VerificationResult result = Pass(method, true, new() { NativeTarget = target });
        NativeSymbol symbol = Assert.Single(result.NativeObject!.Symbols);
        return result.NativeObject.Image.AsSpan(symbol.Offset, symbol.Size).ToArray();
    }

    private protected void WithVerifiedSource(string code, Action<MethodVerifier> test)
    {
        SourceDocument source = SourceDocument.Parse("kernel.zcs", code);
        var input = ZephyrCompilation.Create([source]);
        SemanticModel model = input.Compilation.GetSemanticModel(source.Tree);
        var declaration = source.Tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var symbol = (IMethodSymbol)model.GetDeclaredSymbol(declaration)!;
        var method = new MethodContract(symbol, declaration, model);
        var contracts = new Dictionary<IMethodSymbol, MethodContract>(SymbolEqualityComparer.Default) { [symbol] = method };
        var options = new VerificationOptions { NativeTarget = target, CheckIntermediateLanguage = true };
        using var prover = new Prover(input, options, default);
        var verifier = new MethodVerifier(input, method, contracts, prover, options, default);
        verifier.Verify();
        test(verifier);
    }
}
