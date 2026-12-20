using System;
using System.Reflection.Metadata;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

internal sealed partial class MethodVerifier
{
    private Value CilBinary(ILOpCode code, State state, CilSlot left, CilSlot right, Location location)
    {
        bool unsigned = code is Div_un or Rem_un or Shr_un or Add_ovf_un or Sub_ovf_un or Mul_ovf_un or
            Cgt_un or Clt_un or Bge_un or Bgt_un or Ble_un or Blt_un or Bne_un;
        bool overflow = code is >= Add_ovf and <= Sub_ovf_un;
        Value a = left.Integer(!unsigned);
        Value b = right.Integer(!unsigned);
        BinaryOperatorKind op = code switch
        {
            Beq or Ceq => BinaryOperatorKind.Equals,
            Bne_un => BinaryOperatorKind.NotEquals,
            Bge or Bge_un => BinaryOperatorKind.GreaterThanOrEqual,
            Bgt or Bgt_un or Cgt or Cgt_un => BinaryOperatorKind.GreaterThan,
            Ble or Ble_un => BinaryOperatorKind.LessThanOrEqual,
            Blt or Blt_un or Clt or Clt_un => BinaryOperatorKind.LessThan,
            Add or Add_ovf or Add_ovf_un => BinaryOperatorKind.Add,
            Sub or Sub_ovf or Sub_ovf_un => BinaryOperatorKind.Subtract,
            Mul or Mul_ovf or Mul_ovf_un => BinaryOperatorKind.Multiply,
            Div or Div_un => BinaryOperatorKind.Divide,
            Rem or Rem_un => BinaryOperatorKind.Remainder,
            And => BinaryOperatorKind.And,
            Or => BinaryOperatorKind.Or,
            Xor => BinaryOperatorKind.ExclusiveOr,
            Shl => BinaryOperatorKind.LeftShift,
            Shr or Shr_un => BinaryOperatorKind.RightShift,
            _ => throw CilImage.Unsupported(_method, $"Cannot model {code}.")
        };
        return _numbers.Binary(state, op, a, b, overflow, location);
    }

    private BitVecExpr ConvertCil(State state, BitVecExpr input, ILOpCode code, Location location)
    {
        Word result = code switch
        {
            Conv_i1 or Conv_ovf_i1 or Conv_ovf_i1_un => new(8, true),
            Conv_u1 or Conv_ovf_u1 or Conv_ovf_u1_un => new(8, false),
            Conv_i2 or Conv_ovf_i2 or Conv_ovf_i2_un => new(16, true),
            Conv_u2 or Conv_ovf_u2 or Conv_ovf_u2_un => new(16, false),
            Conv_i4 or Conv_ovf_i4 or Conv_ovf_i4_un => Word.Int32,
            Conv_u4 or Conv_ovf_u4 or Conv_ovf_u4_un => Word.UInt32,
            Conv_i8 or Conv_ovf_i8 or Conv_ovf_i8_un => new(64, true),
            Conv_u8 or Conv_ovf_u8 or Conv_ovf_u8_un => Word.UInt64,
            _ => throw CilImage.Unsupported(_method, $"Cannot model {code}.")
        };
        bool unsigned = code is >= Conv_ovf_i1_un and <= Conv_ovf_u8_un or Conv_u8;
        bool overflow = code is >= Conv_ovf_i1_un and <= Conv_ovf_u8_un or >= Conv_ovf_i1 and <= Conv_ovf_u8;
        return PushValue(_numbers.Convert(state, Value.Number(input, new Word(input.SortSize, !unsigned)),
            result, overflow, location));
    }

    private static uint StackWidth(SignatureTypeCode type) => type is SignatureTypeCode.Int64 or SignatureTypeCode.UInt64 ? 64u : 32u;

    private BitVecExpr PushValue(Value value) => value.Scalar is BoolExpr boolean
        ? (BitVecExpr)Z.MkITE(boolean, Z.MkBV(1, 32), Z.MkBV(0, 32))
        : _numbers.Resize(value.Bits, value.Word.Signed, Math.Max(32, value.Word.Width));

    private CilSlot PushScalar(Value value) =>
        value is { Exact: not null, Type.Width: >= 32 }
            ? new CilSlot(value.Bits, Exact: value.Exact, ExactSigned: value.Word.Signed)
            : PushValue(value);

    private Value FromStack(BitVecExpr value, SignatureTypeCode type)
    {
        if (value.SortSize != StackWidth(type))
        {
            throw CilImage.Unsupported(_method, "Mismatched evaluation stack width.");
        }

        if (type == SignatureTypeCode.Boolean)
        {
            return Value.Boolean(Z.MkNot(Z.MkEq(Z.MkExtract(7, 0, value), Z.MkBV(0, 8))));
        }

        Word word = CilWord(type);
        return Value.Number(_numbers.Resize(value, word.Signed, word.Width), word);
    }

    private Word CilWord(SignatureTypeCode type) => type switch
    {
        SignatureTypeCode.SByte => new(8, true),
        SignatureTypeCode.Byte => new(8, false),
        SignatureTypeCode.Int16 => new(16, true),
        SignatureTypeCode.UInt16 or SignatureTypeCode.Char => new(16, false),
        SignatureTypeCode.Int32 => Word.Int32,
        SignatureTypeCode.UInt32 => Word.UInt32,
        SignatureTypeCode.Int64 => new(64, true),
        SignatureTypeCode.UInt64 => Word.UInt64,
        _ => throw CilImage.Unsupported(_method, $"Unknown CLI type {type}.")
    };
}
