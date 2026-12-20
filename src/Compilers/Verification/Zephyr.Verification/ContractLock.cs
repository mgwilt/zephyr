using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Zephyr.CSharp;

namespace Zephyr.Verification;

/// <summary>A reviewed list of obligations that a change must preserve, even when its new proofs succeed.</summary>
public sealed record ContractLock(string Schema, ImmutableArray<LockedMethod> Methods)
{
    public const string CurrentSchema = "zephyr.contracts/v1";

    public static ContractLock Create(VerificationResult result)
    {
        if (!result.Success)
        {
            throw new InvalidOperationException("Only a successful verification can establish a baseline.");
        }

        return new ContractLock(CurrentSchema,
            result.Methods.Where(m => !m.IsLemma).OrderBy(m => m.Method, StringComparer.Ordinal)
                .Select(m => new LockedMethod(m.Method, m.Signature, m.Contracts, m.ContractHash)).ToImmutableArray());
    }

    /// <summary>Reject malformed, empty or ambiguous review files before starting verification.</summary>
    public void Validate()
    {
        if (Schema != CurrentSchema || Methods.IsDefaultOrEmpty ||
            Methods.Any(m => m == null || string.IsNullOrWhiteSpace(m.Method) || string.IsNullOrWhiteSpace(m.Signature) ||
                m.Contracts.IsDefaultOrEmpty || m.Contracts.Any(string.IsNullOrWhiteSpace) ||
                m.ContractHash?.Length != 64 || !m.ContractHash.All(char.IsAsciiHexDigit)) ||
            Methods.Select(m => m.Method).Distinct(StringComparer.Ordinal).Count() != Methods.Length)
        {
            throw new ArgumentException("Invalid or empty Zephyr contract lock.");
        }
    }

    public VerificationResult Enforce(VerificationResult result)
    {
        Validate();
        var diagnostics = result.Diagnostics.ToBuilder();
        Dictionary<string, MethodVerification> actual = result.Methods.Where(m => !m.IsLemma)
            .ToDictionary(m => m.Method, StringComparer.Ordinal);
        foreach (LockedMethod expected in Methods)
        {
            actual.Remove(expected.Method, out MethodVerification? current);
            if (ContractChange.Compare(expected, current) is { } change)
            {
                string message = change.Kind switch
                {
                    "removed" => "A reviewed method is missing from the verification set.",
                    "signature" => "The signature differs from the reviewed method.",
                    "binding" => "The contract text matches but its bound meaning changed.",
                    _ => "The effects or clauses differ from the reviewed contract."
                };
                diagnostics.Add(new VerificationDiagnostic("ZPH3001", message,
                    current?.Location ?? SourceLocation.None, expected.Method, change.Kind == "binding"
                        ? "Check constants, referenced models, symbol bindings and arithmetic settings."
                        : "Preserve the reviewed contract. Review intentional specification changes separately.",
                    ContractChange: change));
            }
        }

        foreach (MethodVerification added in actual.Values)
        {
            diagnostics.Add(new VerificationDiagnostic("ZPH3001", "A verified method was added outside the reviewed surface.",
                added.Location, added.Method, "Review new contracts before updating the lock.",
                ContractChange: ContractChange.Compare(null, added)));
        }

        return result with
        {
            Diagnostics = diagnostics.ToImmutable(),
            VerifiedImage = diagnostics.Count == 0 ? result.VerifiedImage : [],
            NativeObject = diagnostics.Count == 0 ? result.NativeObject : null
        };
    }
}

public sealed record LockedMethod(string Method, string Signature, ImmutableArray<string> Contracts, string ContractHash);
