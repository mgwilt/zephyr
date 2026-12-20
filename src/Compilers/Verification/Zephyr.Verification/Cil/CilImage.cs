using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Zephyr.Verification;

/// <summary>Reads the PE without loading the user's assembly or executing module initializers.</summary>
internal sealed partial class CilImage : IDisposable
{
    private readonly PEReader _pe;
    private readonly MetadataReader _reader;
    private readonly Dictionary<IMethodSymbol, MethodDefinitionHandle> _methods = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<EntityHandle, MethodContract> _calls = [];

    public CilImage(ImmutableArray<byte> bytes, IEnumerable<MethodContract> contracts,
        IEnumerable<MethodContract>? imports = null, IEnumerable<IAssemblySymbol>? libraries = null)
    {
        _pe = new PEReader(bytes);
        _reader = _pe.GetMetadataReader();
        MethodContract[] methods = [.. contracts];
        MethodContract[] dependencies = imports == null ? [] : [.. imports];
        if (methods.Length > 0)
        {
            MismatchedEnum = BindEnums(methods, libraries ?? []);
            MismatchedRecord = BindRecords(methods);
        }

        foreach (MethodContract method in methods)
        {
            IMethodSymbol symbol = method.Symbol;
            if (method.IsLemma || symbol.ContainingType.ContainingType != null ||
                symbol.Parameters.Any(p => ParameterType(p.Type) == null) ||
                ParameterType(symbol.ReturnType) is not ({ IsScalar: true } or { IsSpan: true } or { IsTuple: true }))
            {
                continue;
            }

            string ns = symbol.ContainingNamespace.IsGlobalNamespace ? "" : symbol.ContainingNamespace.ToDisplayString();
            foreach (TypeDefinitionHandle handle in _reader.TypeDefinitions)
            {
                TypeDefinition type = _reader.GetTypeDefinition(handle);
                if (type.IsNested || !_reader.StringComparer.Equals(type.Name, symbol.ContainingType.MetadataName) ||
                    !_reader.StringComparer.Equals(type.Namespace, ns))
                {
                    continue;
                }

                foreach (MethodDefinitionHandle candidate in type.GetMethods())
                {
                    MethodDefinition definition = _reader.GetMethodDefinition(candidate);
                    if (!_reader.StringComparer.Equals(definition.Name, symbol.MetadataName) ||
                        !definition.Attributes.HasFlag(MethodAttributes.Static) ||
                        !Matches(definition.Signature, symbol))
                    {
                        continue;
                    }

                    if (!_methods.TryAdd(symbol, candidate) || !_calls.TryAdd(candidate, method))
                    {
                        throw new BadImageFormatException($"Ambiguous CIL definition for {symbol}.");
                    }
                }
            }
        }

        if (dependencies.Length > 0)
        {
            BindReferences(dependencies);
        }
    }

    public CilBody Read(MethodContract method)
    {
        if (!_methods.TryGetValue(method.Symbol, out MethodDefinitionHandle handle))
        {
            throw Unsupported(method, "Expected a matching top-level static method with scalar, tuple, record or buffer arguments.");
        }

        return ReadBody(_reader.GetMethodDefinition(handle), method);
    }

    private CilBody ReadBody(MethodDefinition definition, MethodContract method)
    {
        if (definition.RelativeVirtualAddress == 0 || definition.ImplAttributes != MethodImplAttributes.IL ||
            definition.Attributes.HasFlag(MethodAttributes.PinvokeImpl))
        {
            throw Unsupported(method, "The method does not have an ordinary IL body.");
        }

        MethodBodyBlock body = _pe.GetMethodBody(definition.RelativeVirtualAddress);
        if (!body.ExceptionRegions.IsEmpty)
        {
            throw Unsupported(method, "Exception regions are not yet modeled.");
        }

        ImmutableArray<CilType> locals = [];
        if (!body.LocalSignature.IsNil)
        {
            BlobReader signature = _reader.GetBlobReader(_reader.GetStandaloneSignature(body.LocalSignature).Signature);
            if (signature.ReadSignatureHeader().Kind != SignatureKind.LocalVariables || !body.LocalVariablesInitialized ||
                !TryReadLocals(ref signature, out locals))
            {
                throw Unsupported(method, "Expected initialized locals of supported types.");
            }
        }

        return new CilBody(body.GetILContent(), locals, body.MaxStack);
    }

    public (string Name, CilSignature Signature) ResolveMath(int token, MethodContract caller)
    {
        EntityHandle handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind == HandleKind.MemberReference)
        {
            MemberReference member = _reader.GetMemberReference((MemberReferenceHandle)handle);
            if (member.Parent.Kind == HandleKind.TypeReference &&
                TryReadSignature(member.Signature, out CilSignature signature))
            {
                TypeReference parent = _reader.GetTypeReference((TypeReferenceHandle)member.Parent);
                if (_reader.StringComparer.Equals(parent.Namespace, "System") && _reader.StringComparer.Equals(parent.Name, "Math") &&
                    parent.ResolutionScope.Kind == HandleKind.AssemblyReference &&
                    _reader.GetString(_reader.GetAssemblyReference((AssemblyReferenceHandle)parent.ResolutionScope).Name)
                        is "System.Runtime" or "System.Private.CoreLib" &&
                    signature.Parameters.All(p => p == signature.Result))
                {
                    return (_reader.GetString(member.Name), signature);
                }
            }
        }

        throw Unsupported(caller, $"Unmodeled call token 0x{token:x8}.");
    }

    private bool TryReadSignature(BlobHandle handle, out CilSignature signature)
    {
        BlobReader blob = _reader.GetBlobReader(handle);
        SignatureHeader header = blob.ReadSignatureHeader();
        signature = default;
        if (header.IsInstance || header.IsGeneric || header.Kind != SignatureKind.Method ||
            header.CallingConvention != SignatureCallingConvention.Default)
        {
            return false;
        }

        int count = blob.ReadCompressedInteger();
        SignatureTypeCode result = blob.ReadSignatureTypeCode();
        if (!Supported(result) && result != SignatureTypeCode.Void ||
            !TryReadTypes(ref blob, count, out ImmutableArray<SignatureTypeCode> types))
        {
            return false;
        }

        signature = new CilSignature(result, types);
        return true;
    }

    private static bool TryReadTypes(ref BlobReader blob, int count, out ImmutableArray<SignatureTypeCode> types)
    {
        types = [];
        if (count < 0 || count > blob.RemainingBytes)
        {
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<SignatureTypeCode>(count);
        for (int i = 0; i < count; i++)
        {
            SignatureTypeCode type = blob.ReadSignatureTypeCode();
            if (!Supported(type))
            {
                return false;
            }

            builder.Add(type);
        }

        types = builder.MoveToImmutable();
        return blob.RemainingBytes == 0;
    }

    private static bool Supported(SignatureTypeCode code) =>
        code is >= SignatureTypeCode.Boolean and <= SignatureTypeCode.UInt64;

    private static bool IsPrimitive(ITypeSymbol type) =>
        type.SpecialType is SpecialType.System_Void or SpecialType.System_Boolean || Word.From(type) != null;

    public static SignatureTypeCode TypeCode(ITypeSymbol type) =>
        ((type as INamedTypeSymbol)?.EnumUnderlyingType ?? type).SpecialType switch
        {
            SpecialType.System_Void => SignatureTypeCode.Void,
            SpecialType.System_Boolean => SignatureTypeCode.Boolean,
            SpecialType.System_Char => SignatureTypeCode.Char,
            SpecialType.System_SByte => SignatureTypeCode.SByte,
            SpecialType.System_Byte => SignatureTypeCode.Byte,
            SpecialType.System_Int16 => SignatureTypeCode.Int16,
            SpecialType.System_UInt16 => SignatureTypeCode.UInt16,
            SpecialType.System_Int32 => SignatureTypeCode.Int32,
            SpecialType.System_UInt32 => SignatureTypeCode.UInt32,
            SpecialType.System_Int64 => SignatureTypeCode.Int64,
            SpecialType.System_UInt64 => SignatureTypeCode.UInt64,
            _ => throw new BadImageFormatException($"Unsupported CIL signature type {type}.")
        };

    public static VerificationFailure Unsupported(MethodContract method, string message) =>
        new("ZPH4001", "CIL verification declined this method. " + message, method.Location,
            "Check the CIL subset or explicitly select source verification only.");

    public void Dispose() => _pe.Dispose();
}

internal readonly record struct CilSignature(SignatureTypeCode Result, ImmutableArray<SignatureTypeCode> Parameters);

internal sealed record CilBody(ImmutableArray<byte> Bytes, ImmutableArray<CilType> Locals, int MaxStack);
