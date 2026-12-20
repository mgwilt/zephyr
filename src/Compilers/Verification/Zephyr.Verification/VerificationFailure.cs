using System;
using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace Zephyr.Verification;

/// <summary>Stops one method at the first unsatisfied obligation. Callers continue independently.</summary>
internal sealed class VerificationFailure(
    string code,
    string message,
    Location location,
    string? hint = null,
    IReadOnlyDictionary<string, string>? witness = null,
    Location? related = null) : Exception(message)
{
    public string Code { get; } = code;
    public Location Location { get; } = location;
    public string? Hint { get; } = hint;
    public IReadOnlyDictionary<string, string>? Witness { get; } = witness;
    public Location? Related { get; } = related;

    public static VerificationFailure Unsupported(IOperation operation, string? detail = null) =>
        new("ZPH1002", detail ?? $"Unsupported operation '{operation.Kind}'.", operation.Syntax.GetLocation(),
            "Use a supported construct or isolate this operation outside the verified method.");

    public VerificationDiagnostic ToDiagnostic(CSharp.ZephyrCompilation compilation, string? method) =>
        new(Code, Message, compilation.Map(Location), method, Hint, Witness, Related is null ? null : compilation.Map(Related));
}
