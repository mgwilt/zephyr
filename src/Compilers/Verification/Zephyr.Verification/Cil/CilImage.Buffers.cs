using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Microsoft.CodeAnalysis;

namespace Zephyr.Verification;

internal enum CilKind
{
    Scalar,
    Tuple,
    TupleAddress,
    TupleFieldAddress,
    OutAddress,
    Array,
    Span,
    ReadOnlySpan,
    SpanAddress,
    ReadOnlySpanAddress,
    ElementAddress,
    ReadOnlyElementAddress,
    AllocationSize,
    LocalPointer,
    LocalOffset,
    DataHandle,
    DataAddress,
    Null,
    Index,
    Range,
    IndexAddress,
    RangeAddress,
    InlineArray,
    InlineArrayAddress
}

internal readonly record struct CilType(SignatureTypeCode Element, CilKind Kind = CilKind.Scalar,
    CilTupleShape Fields = default, string? EnumName = null, int InlineLength = 0)
{
    public bool IsScalar => Kind == CilKind.Scalar;
    public bool IsTuple => Kind == CilKind.Tuple;
    public bool IsBound => Kind is CilKind.Index or CilKind.Range;
    public bool IsSpan => Kind is CilKind.Span or CilKind.ReadOnlySpan;
    public bool IsSpanAddress => Kind is CilKind.SpanAddress or CilKind.ReadOnlySpanAddress;

    public CilType Address => this with
    {
        Kind = Kind switch
        {
            CilKind.Span => CilKind.SpanAddress,
            CilKind.ReadOnlySpan => CilKind.ReadOnlySpanAddress,
            CilKind.Tuple => CilKind.TupleAddress,
            CilKind.Index => CilKind.IndexAddress,
            CilKind.Range => CilKind.RangeAddress,
            CilKind.InlineArray => CilKind.InlineArrayAddress,
            _ => throw new InvalidOperationException("Expected an addressable value type.")
        }
    };
}

internal readonly record struct SpanMember(CilType Owner, string Name, int Count, CilType Result, bool ByReference = false);

internal sealed partial class CilImage
{
    public static CilType? ParameterType(ITypeSymbol symbol)
    {
        if (IsPrimitive(symbol))
        {
            return ScalarType(symbol);
        }

        if (ProductShape.Get(symbol) is { } product)
        {
            CilTupleShape fields = default;
            foreach (ProductShape.Component field in product.Fields)
            {
                fields = fields.Append(ScalarType(field.Type));
            }

            if (product.IsRecord)
            {
                fields = fields with
                {
                    Record = symbol.ContainingAssembly.Identity.GetDisplayName() + "\0" +
                    ProductShape.Definition((INamedTypeSymbol)symbol)
                };
            }

            return new CilType(default, CilKind.Tuple, fields);
        }

        if (symbol is IArrayTypeSymbol { Rank: 1, IsSZArray: true } array && IsPrimitive(array.ElementType))
        {
            return ScalarType(array.ElementType) with { Kind = CilKind.Array };
        }

        if (symbol is INamedTypeSymbol { Arity: 1, Name: "Span" or "ReadOnlySpan" } span &&
            span.ContainingNamespace.ToDisplayString() == "System" && IsPrimitive(span.TypeArguments[0]) &&
            MethodContract.IsFrameworkType(span))
        {
            return ScalarType(span.TypeArguments[0]) with { Kind = span.Name == "Span" ? CilKind.Span : CilKind.ReadOnlySpan };
        }

        return null;
    }

    private bool Matches(BlobHandle handle, IMethodSymbol method)
    {
        BlobReader blob = _reader.GetBlobReader(handle);
        SignatureHeader header = blob.ReadSignatureHeader();
        if (header.IsInstance || header.IsGeneric || header.Kind != SignatureKind.Method ||
            header.CallingConvention != SignatureCallingConvention.Default ||
            blob.ReadCompressedInteger() != method.Parameters.Length ||
            (method.ReturnsVoid ? blob.ReadSignatureTypeCode() != SignatureTypeCode.Void :
                ReadType(ref blob) is not { } result || result != ParameterType(method.ReturnType)))
        {
            return false;
        }

        foreach (IParameterSymbol parameter in method.Parameters)
        {
            if (ReadType(ref blob) is not { } type || type != ParameterType(parameter.Type))
            {
                return false;
            }
        }

        return blob.RemainingBytes == 0;
    }

    private bool TryReadLocals(ref BlobReader blob, out ImmutableArray<CilType> locals)
    {
        locals = [];
        int count = blob.ReadCompressedInteger();
        if (count < 0 || count > blob.RemainingBytes)
        {
            return false;
        }

        var builder = ImmutableArray.CreateBuilder<CilType>(count);
        for (int i = 0; i < count; i++)
        {
            if (ReadType(ref blob) is not { } type)
            {
                return false;
            }

            builder.Add(type);
        }

        locals = builder.MoveToImmutable();
        return blob.RemainingBytes == 0;
    }

    private CilType? ReadType(ref BlobReader blob, CilType? argument = null, bool allowVoid = false)
    {
        BlobReader start = blob;
        SignatureTypeCode code = blob.ReadSignatureTypeCode();
        if (allowVoid && code == SignatureTypeCode.Void)
        {
            return new CilType(code);
        }

        bool address = code == SignatureTypeCode.ByReference;
        if (address)
        {
            start = blob;
            code = blob.ReadSignatureTypeCode();
        }

        if (code == SignatureTypeCode.TypeHandle)
        {
            // ReadSignatureTypeCode maps both CLASS and VALUETYPE to
            // TypeHandle. These operations require value types.
            blob = start;
            if (blob.ReadByte() != (byte)SignatureTypeKind.ValueType)
            {
                return null;
            }

            EntityHandle handle = blob.ReadTypeHandle();
            if (_records.TryGetValue(handle, out var record))
            {
                return address ? record.Address : record;
            }

            if (!address && BoundType(handle) is { } bound)
            {
                return bound;
            }

            blob = start;
            if (ReadEnum(ref blob) is not { } enumeration)
            {
                return null;
            }

            return address ? enumeration with { Kind = CilKind.TupleFieldAddress } : enumeration;
        }

        if (code == SignatureTypeCode.GenericTypeInstance && blob.ReadByte() == 0x11) // ELEMENT_TYPE_VALUETYPE
        {
            EntityHandle handle = blob.ReadTypeHandle();
            string? name = FrameworkType(handle, "System");
            if (!address && name == null && InlineArrayLength(handle) is { } length &&
                blob.ReadCompressedInteger() == 1 && ReadElement(ref blob, argument) is { } inlineElement &&
                inlineElement.Element != SignatureTypeCode.Boolean)
            {
                return inlineElement with { Kind = CilKind.InlineArray, InlineLength = length };
            }

            if (!address && name != null && name.StartsWith("ValueTuple`", StringComparison.Ordinal))
            {
                return ReadTuple(ref blob, name);
            }

            if (name is not ("Span`1" or "ReadOnlySpan`1") || blob.ReadCompressedInteger() != 1 ||
                ReadElement(ref blob, argument) is not { } element)
            {
                return null;
            }

            var type = element with { Kind = name == "Span`1" ? CilKind.Span : CilKind.ReadOnlySpan };
            return address ? type.Address : type;
        }

        if (address)
        {
            return Supported(code) ? new CilType(code, CilKind.TupleFieldAddress) : null;
        }

        if (code == SignatureTypeCode.SZArray && ReadElement(ref blob, argument) is { } item)
        {
            return item with { Kind = CilKind.Array };
        }

        return Supported(code) ? new CilType(code) : null;
    }

    private CilType? ReadElement(ref BlobReader blob, CilType? argument)
    {
        BlobReader start = blob;
        SignatureTypeCode code = blob.ReadSignatureTypeCode();
        if (code == SignatureTypeCode.GenericTypeParameter && blob.ReadCompressedInteger() == 0)
        {
            return argument;
        }

        if (code == SignatureTypeCode.TypeHandle)
        {
            blob = start;
            return ReadEnum(ref blob);
        }

        return Supported(code) ? new CilType(code) : null;
    }

    private string? FrameworkType(EntityHandle handle, string expectedNamespace)
    {
        if (handle.Kind != HandleKind.TypeReference)
        {
            return null;
        }

        TypeReference type = _reader.GetTypeReference((TypeReferenceHandle)handle);
        if (type.ResolutionScope.Kind != HandleKind.AssemblyReference ||
            !_reader.StringComparer.Equals(type.Namespace, expectedNamespace))
        {
            return null;
        }

        AssemblyReference assembly = _reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
        if (expectedNamespace == "System.Linq")
        {
            return _reader.StringComparer.Equals(assembly.Name, "System.Linq") ? _reader.GetString(type.Name) : null;
        }

        return _reader.GetString(assembly.Name) is "System.Runtime" or "System.Private.CoreLib" or "System.Memory" or
            "System.Runtime.InteropServices" ? _reader.GetString(type.Name) : null;
    }

    public MethodContract? DirectCall(int token)
    {
        EntityHandle handle = MetadataTokens.EntityHandle(token);
        return _calls.TryGetValue(handle, out MethodContract? target) ? target : null;
    }

    // A whole stack allocation has an implicit zero offset and a fixed
    // length. It needs no descriptor even if another local holds a slice.
    // Only elide a slot when every definition comes directly from the
    // allocation constructor and no branch can enter at the store.
    public HashSet<int> NativeDescriptors(CilBody body, Dictionary<int, CilInstruction> instructions,
        bool slicedArguments = false)
    {
        if (!slicedArguments && !instructions.Values.Any(i =>
            i.Code == ILOpCode.Call && ResolveSpan((int)i.Operand) is { Name: "Slice" }))
        {
            return [];
        }

        HashSet<int> slots = Enumerable.Range(0, body.Locals.Length).Where(i => body.Locals[i].IsSpan).ToHashSet();
        if (!instructions.Values.Any(i => i.Code == ILOpCode.Localloc))
        {
            return slots;
        }

        HashSet<int> whole = instructions.Values.Where(i => i.Code == ILOpCode.Newobj &&
            ResolveSpan((int)i.Operand) is { Name: ".ctor", Count: 2, Owner.Kind: CilKind.Span })
            .Select(i => i.Next).ToHashSet();
        whole.ExceptWith(instructions.Values.SelectMany(i => i.Targets ?? []));
        foreach (var stores in instructions.Values.Where(i => i.Code is
            >= ILOpCode.Stloc_0 and <= ILOpCode.Stloc_3 or ILOpCode.Stloc or ILOpCode.Stloc_s)
            .GroupBy(i => i.LocalSlot))
        {
            if (stores.All(i => whole.Contains(i.Offset)))
            {
                slots.Remove(stores.Key);
            }
        }

        return slots;
    }

    public SpanMember? ResolveSpan(int token)
    {
        EntityHandle handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MemberReference)
        {
            return null;
        }

        MemberReference member = _reader.GetMemberReference((MemberReferenceHandle)handle);
        if (member.Parent.Kind != HandleKind.TypeSpecification)
        {
            return null;
        }

        BlobReader instance = _reader.GetBlobReader(_reader.GetTypeSpecification((TypeSpecificationHandle)member.Parent).Signature);
        if (ReadType(ref instance) is not { IsSpan: true } owner || instance.RemainingBytes != 0)
        {
            return null;
        }

        BlobReader blob = _reader.GetBlobReader(member.Signature);
        SignatureHeader header = blob.ReadSignatureHeader();
        string name = _reader.GetString(member.Name);
        int count = blob.ReadCompressedInteger();
        if (header.IsInstance == (name == "op_Implicit") || header.IsGeneric || header.Kind != SignatureKind.Method ||
            header.CallingConvention != SignatureCallingConvention.Default)
        {
            return null;
        }

        CilType element = owner with { Kind = CilKind.Scalar };
        CilType result;
        switch (name)
        {
            case ".ctor" when count is 1 or 3:
                if (blob.ReadSignatureTypeCode() != SignatureTypeCode.Void)
                {
                    return null;
                }

                BlobReader parameter = blob;
                if (count == 1 && parameter.ReadSignatureTypeCode() == SignatureTypeCode.ByReference &&
                    parameter.ReadSignatureTypeCode() == SignatureTypeCode.GenericTypeParameter &&
                    parameter.ReadCompressedInteger() == 0 && parameter.RemainingBytes == 0)
                {
                    return new SpanMember(owner, name, count, owner, ByReference: true);
                }

                if (ReadType(ref blob, element) != (element with { Kind = CilKind.Array }) ||
                    count == 3 && (blob.ReadSignatureTypeCode() != SignatureTypeCode.Int32 ||
                        blob.ReadSignatureTypeCode() != SignatureTypeCode.Int32) || blob.RemainingBytes != 0)
                {
                    return null;
                }

                return new SpanMember(owner, name, count, owner);
            case ".ctor" when count == 2:
                if (blob.ReadSignatureTypeCode() != SignatureTypeCode.Void ||
                    blob.ReadSignatureTypeCode() != SignatureTypeCode.Pointer ||
                    blob.ReadSignatureTypeCode() != SignatureTypeCode.Void ||
                    blob.ReadSignatureTypeCode() != SignatureTypeCode.Int32 || blob.RemainingBytes != 0)
                {
                    return null;
                }

                return new SpanMember(owner, name, count, owner);
            case "get_Item" when count == 1:
                bool readOnly = owner.Kind == CilKind.ReadOnlySpan;
                if (readOnly && (blob.ReadSignatureTypeCode() != SignatureTypeCode.RequiredModifier ||
                    FrameworkType(blob.ReadTypeHandle(), "System.Runtime.InteropServices") != "InAttribute"))
                {
                    return null;
                }

                if (blob.ReadSignatureTypeCode() != SignatureTypeCode.ByReference ||
                    ReadElement(ref blob, element) != element)
                {
                    return null;
                }

                result = element with { Kind = readOnly ? CilKind.ReadOnlyElementAddress : CilKind.ElementAddress };
                break;
            case "get_Length" or "get_IsEmpty" when count == 0:
                result = new CilType(name == "get_Length" ? SignatureTypeCode.Int32 : SignatureTypeCode.Boolean);
                if (ReadType(ref blob) != result)
                {
                    return null;
                }

                break;
            case "Slice" when count is 1 or 2:
                if (ReadType(ref blob, element) != owner)
                {
                    return null;
                }

                result = owner;
                break;
            case "Clear" when count == 0 && owner.Kind == CilKind.Span:
            case "Fill" when count == 1 && owner.Kind == CilKind.Span:
                if (blob.ReadSignatureTypeCode() != SignatureTypeCode.Void ||
                    count == 1 && ReadElement(ref blob, element) != element || blob.RemainingBytes != 0)
                {
                    return null;
                }

                return new SpanMember(owner, name, count, new CilType(SignatureTypeCode.Void));
            case "CopyTo" or "TryCopyTo" when count == 1:
                result = new CilType(name == "CopyTo" ? SignatureTypeCode.Void : SignatureTypeCode.Boolean);
                if (blob.ReadSignatureTypeCode() != result.Element ||
                    ReadType(ref blob, element) != (element with { Kind = CilKind.Span }) || blob.RemainingBytes != 0)
                {
                    return null;
                }

                return new SpanMember(owner, name, count, result);
            case "ToArray" when count == 0:
                result = element with { Kind = CilKind.Array };
                return ReadType(ref blob, element) == result && blob.RemainingBytes == 0
                    ? new SpanMember(owner, name, count, result) : null;
            case "op_Implicit" when count == 1:
                if (ReadType(ref blob, element) is not { IsSpan: true } target ||
                    ReadType(ref blob, element) is not { } input || (input with { Kind = CilKind.Scalar }) != element ||
                    (target with { Kind = CilKind.Scalar }) != element || blob.RemainingBytes != 0 ||
                    !(input.Kind == CilKind.Array && target == owner ||
                      input == owner && input.Kind == CilKind.Span && target.Kind == CilKind.ReadOnlySpan))
                {
                    return null;
                }

                return new SpanMember(input, name, count, target);
            default:
                return null;
        }

        for (int i = 0; i < count; i++)
        {
            if (blob.ReadSignatureTypeCode() != SignatureTypeCode.Int32)
            {
                return null;
            }
        }

        return blob.RemainingBytes == 0 ? new SpanMember(owner, name, count, result) : null;
    }
}
