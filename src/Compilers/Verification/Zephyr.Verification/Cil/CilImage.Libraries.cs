using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;

namespace Zephyr.Verification;

internal sealed partial class CilImage
{
    // A MemberRef token has no target body in this image. Bind it to an
    // already checked definition by assembly identity, type and full signature.
    private void BindReferences(IEnumerable<MethodContract> imports)
    {
        var methods = imports.ToLookup(m => (m.Symbol.ContainingAssembly.Name,
            m.Symbol.ContainingNamespace.IsGlobalNamespace ? "" : m.Symbol.ContainingNamespace.ToDisplayString(),
            m.Symbol.ContainingType.MetadataName, m.Symbol.MetadataName));
        if (methods.Count == 0)
        {
            return;
        }

        foreach (MemberReferenceHandle handle in _reader.MemberReferences)
        {
            MemberReference member = _reader.GetMemberReference(handle);
            if (member.Parent.Kind != HandleKind.TypeReference || member.GetKind() != MemberReferenceKind.Method)
            {
                continue;
            }

            TypeReference type = _reader.GetTypeReference((TypeReferenceHandle)member.Parent);
            if (type.ResolutionScope.Kind != HandleKind.AssemblyReference)
            {
                continue;
            }

            AssemblyReference assembly = _reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
            var key = (_reader.GetString(assembly.Name), _reader.GetString(type.Namespace),
                _reader.GetString(type.Name), _reader.GetString(member.Name));
            foreach (MethodContract method in methods[key])
            {
                AssemblyIdentity identity = method.Symbol.ContainingAssembly.Identity;
                if (!MatchesIdentity(assembly, identity) || !Matches(member.Signature, method.Symbol))
                {
                    continue;
                }

                if (!_calls.TryAdd(handle, method))
                {
                    throw new BadImageFormatException($"Ambiguous CIL reference to {method.Name}.");
                }
            }
        }
    }

    private bool MatchesIdentity(AssemblyReference assembly, AssemblyIdentity identity) =>
        _reader.StringComparer.Equals(assembly.Name, identity.Name) &&
        assembly.Version == identity.Version && _reader.GetString(assembly.Culture) == identity.CultureName &&
        (assembly.Flags & ~AssemblyFlags.PublicKey) == 0 &&
        _reader.GetBlobBytes(assembly.PublicKeyOrToken).AsSpan().SequenceEqual(
            (assembly.Flags.HasFlag(AssemblyFlags.PublicKey) ? identity.PublicKey : identity.PublicKeyToken).AsSpan());
}
