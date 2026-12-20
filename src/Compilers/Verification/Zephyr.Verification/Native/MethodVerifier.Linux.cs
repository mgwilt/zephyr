using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.Z3;
using Zephyr.Native;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    internal static bool IsLinuxMain(MethodContract method) =>
        method.Symbol is
        {
            Name: "Main",
            ReturnType.SpecialType: SpecialType.System_Byte,
            Parameters: [{ Type: INamedTypeSymbol { Name: "ReadOnlySpan", TypeArguments: [{ SpecialType: SpecialType.System_Byte }] } span }]
        } && IsSpan(span) && method.Total && !method.HasWrites && !method.OfKind("Requires").Any();

    internal NativeObjectFile VerifyLinuxEntry(NativeTarget target, NativeFunction function)
    {
        _prover.Layer = "linux-entry";
        var image = new NativeObjectFile(target, [function], executable: true);
        try
        {
            LinuxImage.Validate(image.Image.AsSpan(), target, function.Code.AsSpan());
        }
        catch (InvalidDataException error)
        {
            throw new VerificationFailure("ZPH5007", error.Message, _method.Location);
        }

        ProveArgumentScan();
        return image;
    }

    // The recognized adapters both start at index zero, load one byte, call
    // on NUL, or increment the low 32 bits and repeat while the sign is clear.
    // Linux supplies a stable C string with a first terminator in live storage.
    private void ProveArgumentScan()
    {
        BitVecExpr pointer = Z.MkBVConst(FreshName("argv.pointer"), 64);
        BitVecExpr length = Z.MkBVConst(FreshName("argv.length"), 64);
        BitVecExpr terminator = Z.MkBVAdd(pointer, length);
        BitVecExpr signedLimit = Z.MkBV(1UL << 63, 64);
        var start = new State(Z.MkAnd(Z.MkBVUGT(pointer, Z.MkBV(0, 64)),
            Z.MkBVUGE(terminator, pointer), Z.MkBVULT(terminator, signedLimit)));
        _prover.RequireConsistent(start, _method.Location);
        BoolExpr Invariant(BitVecExpr counter) => Z.MkAnd(Z.MkBVSGE(counter, Z.MkBV(0, 32)),
            Z.MkBVULE(Z.MkZeroExt(32, counter), length));
        void Check(State state, BoolExpr property, string description) =>
            _prover.Prove(state, property, "ZPH5007", description, _method.Location);

        Check(start, Invariant(Z.MkBV(0, 32)), "The startup scan must begin at a valid index.");
        BitVecExpr index = Z.MkBVConst(FreshName("argv.index"), 32);
        BitVecExpr current = Z.MkZeroExt(32, index);
        BitVecExpr address = Z.MkBVAdd(pointer, current);
        State head = start.Fork(Invariant(index));
        Check(head, Z.MkAnd(Z.MkBVUGE(address, pointer), Z.MkBVULE(address, terminator)),
            "The startup load must lie between the first argument byte and its terminator.");

        // A byte is NUL exactly at the first terminator within this interval.
        State call = head.Fork(Z.MkEq(address, terminator));
        BufferView argument = _entry.Bindings[_method.Symbol.Parameters[0]].Buffer!;
        var domain = (BoolExpr)_entry.Path.Substitute([argument.Address, argument.Length], [pointer, index]);
        Check(call, Z.MkAnd(Z.MkEq(current, length), domain),
            "The call must pass the whole argument without the terminator and satisfy the verified domain.");

        State advance = head.Fork(Z.MkNot(Z.MkEq(address, terminator)));
        BitVecExpr next = Z.MkBVAdd(index, Z.MkBV(1, 32));
        BoolExpr repeat = Z.MkBVSGE(next, Z.MkBV(0, 32));
        Check(advance.Fork(repeat), Z.MkAnd(Invariant(next), Z.MkBVUGT(next, index),
            Z.MkBVULT(Z.MkBVSub(length, Z.MkZeroExt(32, next)), Z.MkBVSub(length, current))),
            "Each continuing scan step must advance and strictly decrease the remaining byte count.");
        Check(advance.Fork(Z.MkNot(repeat)), Z.MkBVUGT(length, Z.MkBV(int.MaxValue, 64)),
            "Only an unrepresentable argument length can take the scan error exit.");
    }
}
