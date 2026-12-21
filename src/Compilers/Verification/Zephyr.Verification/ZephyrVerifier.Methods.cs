using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Zephyr.CSharp;
using Zephyr.Native;
using Zephyr.Native.Arm64;

namespace Zephyr.Verification;

public sealed partial class ZephyrVerifier
{
    private sealed record MethodCheck(
        MethodVerification Method,
        VerificationDiagnostic? Diagnostic = null,
        NativeFunction? Function = null,
        NativeObjectFile? Executable = null);

    // The contracts, bound operations and metadata are read-only after
    // discovery. Each worker owns its prover, solver context and machine
    // state. Only the coordinator reads or mutates the incremental cache.
    private static MethodCheck[] VerifyMethods(
        ZephyrCompilation input, VerificationOptions options, CilImage? cil,
        MethodContract[] ordered, IReadOnlyDictionary<IMethodSymbol, MethodContract> contracts,
        IReadOnlyDictionary<IMethodSymbol, MethodContract> resolved, VerificationSession.Snapshot? snapshot,
        VerificationSession.Snapshot? previous, CancellationToken cancellationToken, VerifiedCandidate? peer)
    {
        var results = new MethodCheck[ordered.Length];
        var pending = new List<int>(ordered.Length);
        for (int i = 0; i < ordered.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot?.Lookup(ordered[i], contracts, cil, previous, cancellationToken) is { } cached)
            {
                results[i] = new MethodCheck(cached.Method, Function: cached.Function);
            }
            else
            {
                pending.Add(i);
            }
        }

        if (pending.Count < 2 || options.MaxDegreeOfParallelism == 1)
        {
            foreach (int index in pending)
            {
                results[index] = CheckMethod(ordered[index]);
            }
        }
        else
        {
            var settings = new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Min(pending.Count, options.MaxDegreeOfParallelism),
                TaskScheduler = TaskScheduler.Default
            };
            try
            {
                Parallel.For(0, pending.Count, settings, i =>
                {
                    int index = pending[i];
                    results[index] = CheckMethod(ordered[index]);
                });
            }
            catch (AggregateException error) when (error.Flatten().InnerExceptions.All(e => e is BadImageFormatException))
            {
                throw new BadImageFormatException("Invalid CIL encountered during verification.", error);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return results;

        MethodCheck CheckMethod(MethodContract contract)
        {
            cancellationToken.ThrowIfCancellationRequested();
            VerificationOptions local = contract.IsLemma ? options with
            {
                CheckIntermediateLanguage = false,
                NativeTarget = null,
                NativeExecutable = false,
                NativeLibraryName = null
            } : options;
            using var prover = new Prover(input, local, cancellationToken) { Layer = contract.IsLemma ? "lemma" : "source" };
            var verifier = new MethodVerifier(input, contract, resolved, prover, local, cancellationToken);
            VerificationDiagnostic? diagnostic = null;
            NativeObjectFile? executable = null;
            NativeFunction? function = null;
            string? hash = null;
            string? guardHash = null;
            string? nativeHash = null;
            try
            {
                verifier.Verify();
                if (cil != null && !contract.IsLemma)
                {
                    try
                    {
                        hash = verifier.VerifyCil(cil);
                    }
                    catch (VerificationFailure failure) when (peer != null && peer.CanCompareExits(contract, failure))
                    {
                        MethodCheck exits = CompareExits(input, contract, resolved, peer, cil, local, cancellationToken);
                        if (exits.Diagnostic?.Code == "ZPH4002" &&
                            failure.Witness?.ContainsKey("$cilElement") == true)
                        {
                            // Prefer the observed byte of a particular store over
                            // an arbitrary value allowed by a weak exit invariant.
                            throw;
                        }

                        return exits;
                    }

                    guardHash = verifier.VerifyGuard(cil);
                }

                if (local.NativeTarget is { } platform &&
                    (!options.NativeExecutable || !contract.IsModel && MethodVerifier.IsLinuxMain(contract)))
                {
                    Arm64Function program = Arm64Lowerer.Compile(contract, cil!, options.MaxPaths, verifier.ObservedLocals);
                    MethodVerifier reference = verifier.NativeReference();
                    if (platform == NativeTarget.LinuxX64)
                    {
                        function = X64Lowerer.Compile(program, contract);
                        reference.VerifyX64(function.Code);
                    }
                    else
                    {
                        reference.VerifyArm64(program.Words);
                        function = new NativeFunction(program.Symbol, program.Prototype, ImmutableArray.Create(program.GetBytes()));
                    }

                    if (options.NativeExecutable)
                    {
                        executable = reference.VerifyLinuxEntry(platform, function);
                    }

                    nativeHash = Convert.ToHexStringLower(SHA256.HashData(function.Code.AsSpan()));
                }
            }
            catch (VerificationFailure failure)
            {
                diagnostic = failure.ToDiagnostic(input, contract.Name);
            }

            var method = contract.Report(input, prover.Obligations, verifier.Dependencies, diagnostic == null) with
            {
                CilSha256 = hash,
                GuardSha256 = guardHash,
                Arm64Sha256 = options.NativeTarget == NativeTarget.LinuxX64 ? null : nativeHash,
                X64Sha256 = options.NativeTarget == NativeTarget.LinuxX64 ? nativeHash : null
            };
            return new MethodCheck(method, diagnostic, function, executable);
        }
    }
}
