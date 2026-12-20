using System.Collections.Immutable;

namespace Zephyr.Verification;

/// <summary>
/// A single edit to a reviewed contract. Replace Removed at the zero-based
/// ClauseOffset with Added to recover the candidate's ordered clauses.
/// A binding change has identical text but a different semantic digest.
/// </summary>
public sealed record ContractChange(
    string Kind,
    string? ReviewedSignature,
    string? CandidateSignature,
    string? ReviewedHash,
    string? CandidateHash,
    int ClauseOffset,
    ImmutableArray<string> Removed,
    ImmutableArray<string> Added)
{
    internal static ContractChange? Compare(LockedMethod? reviewed, MethodVerification? candidate)
    {
        ImmutableArray<string> before = reviewed?.Contracts ?? [];
        ImmutableArray<string> after = candidate?.Contracts ?? [];
        int prefix = 0;
        while (prefix < before.Length && prefix < after.Length && before[prefix] == after[prefix])
        {
            prefix++;
        }

        int left = before.Length;
        int right = after.Length;
        while (left > prefix && right > prefix && before[left - 1] == after[right - 1])
        {
            left--;
            right--;
        }

        string? kind = (reviewed, candidate) switch
        {
            (null, _) => "added",
            (_, null) => "removed",
            _ when reviewed.Signature != candidate.Signature => "signature",
            _ when prefix != left || prefix != right => "clauses",
            _ when reviewed.ContractHash != candidate.ContractHash => "binding",
            _ => null
        };

        return kind == null ? null : new ContractChange(kind, reviewed?.Signature, candidate?.Signature,
            reviewed?.ContractHash, candidate?.ContractHash, prefix, before[prefix..left], after[prefix..right]);
    }
}
