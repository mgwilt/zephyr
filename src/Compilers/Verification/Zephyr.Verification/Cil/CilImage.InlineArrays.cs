using System;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

internal readonly record struct InlineArrayMember(CilType Buffer, CilType Result);

internal sealed partial class CilImage
{
    private const string CompilerServices = "System.Runtime.CompilerServices";

    // Recognize both the framework's fixed types and Roslyn's synthesized
    // generic struct. For the latter, the attribute, not the type name,
    // tells the runtime how many times to repeat the single field.
    private int? InlineArrayLength(EntityHandle handle)
    {
        if (FrameworkType(handle, CompilerServices) is { } name)
        {
            const string Prefix = "InlineArray";
            if (name.StartsWith(Prefix, StringComparison.Ordinal) && name.EndsWith("`1", StringComparison.Ordinal) &&
                name.Length > Prefix.Length + 2 && name[Prefix.Length] != '0' &&
                int.TryParse(name.AsSpan(Prefix.Length, name.Length - Prefix.Length - 2),
                    NumberStyles.None, CultureInfo.InvariantCulture, out int length) && length is >= 2 and <= 16)
            {
                return length;
            }

            return null;
        }

        if (handle.Kind != HandleKind.TypeDefinition)
        {
            return null;
        }

        TypeDefinition type = _reader.GetTypeDefinition((TypeDefinitionHandle)handle);
        if (!type.Namespace.IsNil || type.IsNested || type.GetGenericParameters().Count != 1 ||
            type.Attributes != (TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit) ||
            FrameworkType(type.BaseType, "System") != "ValueType" || type.GetFields().Count != 1 ||
            type.GetMethods().Count != 0 || !type.GetLayout().IsDefault || type.GetCustomAttributes().Count != 1)
        {
            return null;
        }

        FieldDefinition field = _reader.GetFieldDefinition(type.GetFields().Single());
        BlobReader signature = _reader.GetBlobReader(field.Signature);
        if (field.Attributes != FieldAttributes.Private || signature.ReadSignatureHeader().RawValue != (byte)SignatureKind.Field ||
            signature.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeParameter ||
            signature.ReadCompressedInteger() != 0 || signature.RemainingBytes != 0)
        {
            return null;
        }

        CustomAttribute attribute = _reader.GetCustomAttribute(type.GetCustomAttributes().Single());
        if (attribute.Constructor.Kind != HandleKind.MemberReference)
        {
            return null;
        }

        MemberReference member = _reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
        BlobReader constructor = _reader.GetBlobReader(member.Signature);
        BlobReader value = _reader.GetBlobReader(attribute.Value);
        if (FrameworkType(member.Parent, CompilerServices) != "InlineArrayAttribute" ||
            !_reader.StringComparer.Equals(member.Name, ".ctor") ||
            constructor.ReadSignatureHeader().RawValue != (byte)SignatureAttributes.Instance ||
            constructor.ReadCompressedInteger() != 1 || constructor.ReadSignatureTypeCode() != SignatureTypeCode.Void ||
            constructor.ReadSignatureTypeCode() != SignatureTypeCode.Int32 || constructor.RemainingBytes != 0 ||
            value.RemainingBytes != 8 || value.ReadUInt16() != 1)
        {
            return null;
        }

        int count = value.ReadInt32();
        return count > 0 && value.ReadUInt16() == 0 &&
            _reader.StringComparer.Equals(type.Name, FormattableString.Invariant($"<>y__InlineArray{count}`1")) ? count : null;
    }

    public InlineArrayMember? ResolveInlineArray(int token)
    {
        EntityHandle handle = MetadataTokens.EntityHandle(token);
        if (handle.Kind != HandleKind.MethodSpecification)
        {
            return null;
        }

        MethodSpecification call = _reader.GetMethodSpecification((MethodSpecificationHandle)handle);
        if (call.Method.Kind != HandleKind.MethodDefinition)
        {
            return null;
        }

        MethodDefinition method = _reader.GetMethodDefinition((MethodDefinitionHandle)call.Method);
        CilKind kind = _reader.GetString(method.Name) switch
        {
            "InlineArrayElementRef" => CilKind.ElementAddress,
            "InlineArrayAsSpan" => CilKind.Span,
            "InlineArrayAsReadOnlySpan" => CilKind.ReadOnlySpan,
            _ => CilKind.Scalar
        };
        if (kind == CilKind.Scalar || method.RelativeVirtualAddress == 0 || method.ImplAttributes != MethodImplAttributes.IL ||
            method.Attributes != (MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig) ||
            method.GetGenericParameters().Count != 2 ||
            !_reader.StringComparer.Equals(_reader.GetTypeDefinition(method.GetDeclaringType()).Name, "<PrivateImplementationDetails>"))
        {
            return null;
        }

        BlobReader arguments = _reader.GetBlobReader(call.Signature);
        if (arguments.ReadSignatureHeader().RawValue != (byte)SignatureKind.MethodSpecification ||
            arguments.ReadCompressedInteger() != 2 || ReadType(ref arguments) is not { Kind: CilKind.InlineArray } buffer ||
            ReadElement(ref arguments, null) is not { } element ||
            buffer != (element with { Kind = CilKind.InlineArray, InlineLength = buffer.InlineLength }) ||
            arguments.RemainingBytes != 0)
        {
            return null;
        }

        // The helper takes ref TBuffer and an Int32 index or length.
        BlobReader signature = _reader.GetBlobReader(method.Signature);
        if (!InlineSignature(ref signature, 2, 2) || !InlineResult(ref signature, kind, 1) ||
            !ReferenceToParameter(ref signature, 0) || signature.ReadSignatureTypeCode() != SignatureTypeCode.Int32 ||
            signature.RemainingBytes != 0 || !ValidateInlineBody(method, kind))
        {
            return null;
        }

        return new InlineArrayMember(buffer, element with { Kind = kind });
    }

    // Prove the meaning of the compiler helper by matching the whole body,
    // including generic arguments on each Unsafe and MemoryMarshal call.
    // A matching helper name or calling convention alone is insufficient.
    private bool ValidateInlineBody(MethodDefinition method, CilKind result)
    {
        MethodBodyBlock body = _pe.GetMethodBody(method.RelativeVirtualAddress);
        if (!body.ExceptionRegions.IsEmpty || !body.LocalSignature.IsNil || body.MaxStack < 2)
        {
            return false;
        }

        string operation = result switch
        {
            CilKind.ElementAddress => "Add",
            CilKind.Span => "CreateSpan",
            _ => "CreateReadOnlySpan"
        };
        BlobReader il = body.GetILReader();
        return Expect(ref il, Ldarg_0) &&
            (result != CilKind.ReadOnlySpan || InlineCall(ref il, "AsRef")) &&
            InlineCall(ref il, "As") && Expect(ref il, Ldarg_1) && InlineCall(ref il, operation) &&
            Expect(ref il, Ret) && il.RemainingBytes == 0;
    }

    private bool InlineCall(ref BlobReader il, string operation)
    {
        if (!Expect(ref il, Call) || MetadataTokens.EntityHandle(il.ReadInt32()) is not
            { Kind: HandleKind.MethodSpecification } handle)
        {
            return false;
        }

        MethodSpecification call = _reader.GetMethodSpecification((MethodSpecificationHandle)handle);
        if (call.Method.Kind != HandleKind.MemberReference)
        {
            return false;
        }

        MemberReference member = _reader.GetMemberReference((MemberReferenceHandle)call.Method);
        bool marshal = operation is "CreateSpan" or "CreateReadOnlySpan";
        if (!_reader.StringComparer.Equals(member.Name, operation) ||
            (marshal ? FrameworkType(member.Parent, "System.Runtime.InteropServices") != "MemoryMarshal" :
                FrameworkType(member.Parent, CompilerServices) != "Unsafe"))
        {
            return false;
        }

        // AsRef<TBuffer>, As<TBuffer, TElement>, then Add<TElement>
        // or Create[ReadOnly]Span<TElement>. The first two return ref T.
        int arity = operation == "As" ? 2 : 1;
        bool hasCount = marshal || operation == "Add";
        BlobReader arguments = _reader.GetBlobReader(call.Signature);
        if (arguments.ReadSignatureHeader().RawValue != (byte)SignatureKind.MethodSpecification ||
            arguments.ReadCompressedInteger() != arity || !MethodParameter(ref arguments, hasCount ? 1 : 0) ||
            arity == 2 && !MethodParameter(ref arguments, 1) || arguments.RemainingBytes != 0)
        {
            return false;
        }

        BlobReader signature = _reader.GetBlobReader(member.Signature);
        CilKind kind = operation switch
        {
            "CreateSpan" => CilKind.Span,
            "CreateReadOnlySpan" => CilKind.ReadOnlySpan,
            _ => CilKind.ElementAddress
        };
        return InlineSignature(ref signature, arity, hasCount ? 2 : 1) && InlineResult(ref signature, kind, arity - 1) &&
            ReferenceToParameter(ref signature, 0) && (!hasCount || signature.ReadSignatureTypeCode() == SignatureTypeCode.Int32) &&
            signature.RemainingBytes == 0;
    }

    private bool InlineResult(ref BlobReader signature, CilKind kind, int parameter) => kind switch
    {
        CilKind.ElementAddress => ReferenceToParameter(ref signature, parameter),
        CilKind.Span => SpanOfMethodParameter(ref signature, "Span`1", parameter),
        CilKind.ReadOnlySpan => SpanOfMethodParameter(ref signature, "ReadOnlySpan`1", parameter),
        _ => false
    };

    private static bool InlineSignature(ref BlobReader signature, int arity, int parameters) =>
        signature.ReadSignatureHeader().RawValue == (byte)SignatureAttributes.Generic &&
        signature.ReadCompressedInteger() == arity && signature.ReadCompressedInteger() == parameters;

    private static bool ReferenceToParameter(ref BlobReader signature, int index) =>
        signature.ReadSignatureTypeCode() == SignatureTypeCode.ByReference && MethodParameter(ref signature, index);

    private static bool MethodParameter(ref BlobReader signature, int index) =>
        signature.ReadSignatureTypeCode() == SignatureTypeCode.GenericMethodParameter && signature.ReadCompressedInteger() == index;
}
