using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;

namespace Zephyr.Verification;

internal sealed partial class CilImage
{
    public CilBody ReadGuard(MethodContract method)
    {
        if (!_methods.TryGetValue(method.Symbol, out var handle))
        {
            throw InvalidGuard(method, "Could not resolve the kernel.");
        }

        MethodDefinition kernel = _reader.GetMethodDefinition(handle);
        if ((kernel.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Private)
        {
            throw InvalidGuard(method, "The kernel must be private.");
        }

        string name = method.Symbol.MetadataName + "Checked";
        MethodDefinition? guard = null;
        foreach (var candidate in _reader.GetTypeDefinition(kernel.GetDeclaringType()).GetMethods())
        {
            MethodDefinition definition = _reader.GetMethodDefinition(candidate);
            if (!_reader.StringComparer.Equals(definition.Name, name) || !Matches(definition.Signature, method.Symbol))
            {
                continue;
            }

            if (guard != null || (definition.Attributes & ~MethodAttributes.HideBySig) !=
                (MethodAttributes.Public | MethodAttributes.Static) || !MatchesGuardParameters(definition, method.Symbol))
            {
                throw InvalidGuard(method, $"Expected one public static '{name}' with the kernel's required parameters.");
            }

            guard = definition;
        }

        return guard is { } entry ? ReadBody(entry, method) : throw InvalidGuard(method, $"Missing '{name}'.");
    }

    // A caller can use named arguments. The bytes of a signature alone do
    // not fix the binding of those names to positions.
    private bool MatchesGuardParameters(MethodDefinition guard, IMethodSymbol method)
    {
        int count = 0;
        foreach (var handle in guard.GetParameters())
        {
            Parameter parameter = _reader.GetParameter(handle);
            if (parameter.SequenceNumber == 0)
            {
                continue;
            }

            if (count >= method.Parameters.Length || parameter.SequenceNumber != count + 1 ||
                parameter.Attributes != ParameterAttributes.None ||
                !_reader.StringComparer.Equals(parameter.Name, method.Parameters[count].Name))
            {
                return false;
            }

            count++;
        }

        return count == method.Parameters.Length;
    }

    // Only the executable helper in the same contracts assembly as the
    // boundary marker has the meaning of the logical Disjoint predicate.
    public CilType? ResolveDisjoint(int token, MethodContract method)
    {
        if (!method.CheckedEntryPoint || ReadSpanMethod(token, out var member) is not { } span ||
            member.Parent.Kind != HandleKind.TypeReference || !_reader.StringComparer.Equals(member.Name, "Disjoint"))
        {
            return null;
        }

        TypeReference type = _reader.GetTypeReference((TypeReferenceHandle)member.Parent);
        if (type.ResolutionScope.Kind != HandleKind.AssemblyReference ||
            !_reader.StringComparer.Equals(type.Namespace, "Zephyr") || !_reader.StringComparer.Equals(type.Name, "Guard"))
        {
            return null;
        }

        var attribute = method.Symbol.GetAttributes().Select(a => a.AttributeClass)
            .First(a => MethodContract.IsContractType(a) && a!.Name == "CheckedEntryPointAttribute")!;
        AssemblyReference assembly = _reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
        BlobReader signature = _reader.GetBlobReader(member.Signature);
        return MatchesIdentity(assembly, attribute.ContainingAssembly.Identity) && StaticGeneric(ref signature, 2) &&
            signature.ReadSignatureTypeCode() == SignatureTypeCode.Boolean &&
            ReadOnlySpanOfMethodParameter(ref signature) && ReadOnlySpanOfMethodParameter(ref signature) &&
            signature.RemainingBytes == 0 ? span : null;
    }

    public static VerificationFailure InvalidGuard(MethodContract method, string detail) =>
        new("ZPH4003", $"Invalid checked entry point '{method.Symbol.Name}Checked'. " + detail,
            method.Location, DiagnosticHelp.Explain("ZPH4003"));
}
