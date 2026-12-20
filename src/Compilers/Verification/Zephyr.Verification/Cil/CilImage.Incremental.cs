using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Security.Cryptography;
using System.Threading;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

internal sealed partial class CilImage
{
    // The instruction stream alone is insufficient. The same token can name
    // a different member, and a compiler data field can change in place.
    // Resolve against the new image even for an unchanged source method.
    public string? ProofKey(MethodContract method, CancellationToken cancellation, ISet<MethodContract>? callees = null)
    {
        try
        {
            CilBody body = Read(method);
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            if (!WriteBody(writer, method, body, cancellation, callees) ||
                method.CheckedEntryPoint && !WriteBody(writer, method, ReadGuard(method), cancellation, callees))
            {
                return null;
            }

            return Convert.ToHexStringLower(SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length))));
        }
        catch (VerificationFailure)
        {
            // A cache miss defers all diagnostics to ordinary verification.
            return null;
        }
    }

    private bool WriteBody(BinaryWriter writer, MethodContract method, CilBody body,
        CancellationToken cancellation, ISet<MethodContract>? callees)
    {
        writer.Write(body.MaxStack);
        writer.Write(body.Locals.Length);
        foreach (CilType local in body.Locals)
        {
            WriteType(writer, local);
        }

        writer.Write(body.Bytes.Length);
        writer.Write(body.Bytes.AsSpan());
        var instructions = CilInstruction.Decode(body, method, allowLoop: true);
        foreach (CilInstruction instruction in instructions.Values.OrderBy(i => i.Offset))
        {
            cancellation.ThrowIfCancellationRequested();
            if (CilInstruction.HasToken(instruction.Code) && !WriteToken(writer, method, instruction, callees))
            {
                return false;
            }
        }

        return true;
    }

    private bool WriteToken(BinaryWriter writer, MethodContract method, CilInstruction instruction, ISet<MethodContract>? callees)
    {
        int token = (int)instruction.Operand;
        switch (instruction.Code)
        {
            case Ldstr:
                string literal = ReadLiteral(token);
                // User strings contain UTF-16 code units. Preserve unpaired
                // surrogates instead of replacing them during UTF-8 encoding.
                writer.Write(literal.Length);
                foreach (char unit in literal)
                {
                    writer.Write((ushort)unit);
                }

                return true;
            case Newarr:
                if (ArrayType(token) is not { } arrayType)
                {
                    return false;
                }

                WriteType(writer, arrayType);
                return true;
            case Initobj:
                if ((TupleType(token) ?? LocalBufferType(token) ?? BoundType(token)) is not { } type)
                {
                    return false;
                }

                WriteType(writer, type);
                return true;
            case Ldfld or Ldflda or Stfld:
                (CilType owner, int field) = ResolveTupleField(token, method);
                WriteType(writer, owner);
                writer.Write(field);
                return true;
            case Ldsflda or Ldtoken:
                CilData data = ReadData(token, method);
                writer.Write(data.Address);
                writer.Write(data.Bytes.Length);
                writer.Write(data.Bytes.AsSpan());
                return true;
            case Call or Newobj:
                WriteCall(writer, method, token, callees);
                return true;
            default:
                return false;
        }
    }

    private void WriteCall(BinaryWriter writer, MethodContract method, int token, ISet<MethodContract>? callees)
    {
        if (ResolveExceptionConstructor(token) is { } exception)
        {
            writer.Write("exception");
            writer.Write(exception.Type);
            writer.Write(exception.Arity);
        }
        else if (ResolveRecordMember(token) is { } record)
        {
            writer.Write("record");
            WriteType(writer, record.Owner);
            writer.Write((int)record.Operation);
            writer.Write(record.Index);
        }
        else if (ResolveTupleConstructor(token) is { } tuple)
        {
            writer.Write("tuple");
            WriteType(writer, tuple);
        }
        else if (ResolveDisjoint(token, method) is { } disjoint)
        {
            writer.Write("disjoint");
            WriteType(writer, disjoint);
        }
        else if (ResolveBoundMember(token) is { } member)
        {
            writer.Write("bound");
            WriteType(writer, member.Owner);
            writer.Write(member.Name);
        }
        else if (ResolveSpanComparison(token) is { } comparison)
        {
            writer.Write("span-comparison");
            writer.Write(comparison.Name);
            WriteType(writer, comparison.Input);
            WriteType(writer, comparison.Pattern);
        }
        else if (ResolveSpanSearch(token) is { } search)
        {
            writer.Write("span-search");
            writer.Write(search.Name);
            WriteType(writer, search.Input);
            writer.Write(search.Count);
        }
        else if (ResolveArraySpan(token) is { } arraySpan)
        {
            writer.Write("array-span");
            WriteType(writer, arraySpan.Result);
            writer.Write(arraySpan.Start != null);
            if (arraySpan.Start is { } start)
            {
                WriteType(writer, start);
            }

            writer.Write(arraySpan.HasCount);
        }
        else if (IsArrayMaxLength(token))
        {
            writer.Write("array-max-length");
        }
        else if (ResolveEmptyArray(token) is { } emptyArray)
        {
            writer.Write("array-empty");
            WriteType(writer, emptyArray);
        }
        else if (IsInitializeArray(token))
        {
            writer.Write("array-initialize");
        }
        else if (ResolveEnumerableToArray(token) is { } copiedArray)
        {
            writer.Write("enumerable-to-array");
            WriteType(writer, copiedArray);
        }
        else if (ResolveArrayRange(token) is { } array)
        {
            writer.Write("array-range");
            WriteType(writer, array);
        }
        else if (ResolveCreateSpan(token) is { } initializer)
        {
            writer.Write("data");
            WriteType(writer, initializer);
        }
        else if (ResolveInlineArray(token) is { } inline)
        {
            writer.Write("inline");
            WriteType(writer, inline.Buffer);
            WriteType(writer, inline.Result);
        }
        else if (ResolveSpan(token) is { } span)
        {
            writer.Write("span");
            WriteType(writer, span.Owner);
            writer.Write(span.Name);
            writer.Write(span.Count);
            writer.Write(span.ByReference);
            WriteType(writer, span.Result);
        }
        else if (ResolveBinaryPrimitive(token) is { } primitive)
        {
            writer.Write("binary");
            writer.Write((int)primitive.Operation);
            writer.Write((byte)primitive.Type);
            writer.Write(primitive.BigEndian);
        }
        else if (DirectCall(token) is { } call)
        {
            // Managed calls are modular. Every callee's body must still pass,
            // but the caller depends on its reviewed guarantees.
            writer.Write("verified");
            writer.Write(call.Name);
            writer.Write(call.Hash);
            callees?.Add(call);
        }
        else
        {
            (string name, CilSignature signature) = ResolveMath(token, method);
            writer.Write("math");
            writer.Write(name);
            writer.Write((byte)signature.Result);
            writer.Write(signature.Parameters.Length);
            foreach (SignatureTypeCode parameter in signature.Parameters)
            {
                writer.Write((byte)parameter);
            }
        }
    }

    private static void WriteType(BinaryWriter writer, CilType type)
    {
        writer.Write((byte)type.Element);
        writer.Write((int)type.Kind);
        writer.Write(type.InlineLength);
        writer.Write(type.Fields.Count);
        writer.Write(type.Fields.Codes);
        writer.Write(type.Fields.Record ?? "");
        writer.Write(type.EnumName ?? "");
        for (int i = 0; i < type.Fields.Count; i++)
        {
            writer.Write(type.Fields.EnumAt(i) ?? "");
        }
    }
}
