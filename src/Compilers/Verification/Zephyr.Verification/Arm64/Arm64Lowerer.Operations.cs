using System.Reflection.Metadata;
using Zephyr.Native.Arm64;
using static System.Reflection.Metadata.ILOpCode;

namespace Zephyr.Verification;

internal sealed partial class Arm64Lowerer
{
    private void Binary(ILOpCode op, int target)
    {
        int right = PopSlot(out _);
        int left = PopSlot(out bool wide);
        if (op.IsBranch() || op is >= Ceq and <= Clt_un)
        {
            Condition condition = op switch
            {
                Beq or Ceq => Condition.Equal,
                Bne_un => Condition.NotEqual,
                Bgt or Cgt => Condition.Greater,
                Bgt_un or Cgt_un => Condition.Above,
                Bge => Condition.GreaterOrEqual,
                Bge_un => Condition.AboveOrEqual,
                Blt or Clt => Condition.Less,
                Blt_un or Clt_un => Condition.Below,
                Ble => Condition.LessOrEqual,
                Ble_un => Condition.BelowOrEqual,
                _ => throw Unsupported($"Unsupported comparison {op}.")
            };

            _code.Compare(wide, left, right);
            if (op.IsBranch())
            {
                Jump(target, condition);
            }
            else
            {
                _code.Set(Push(false), condition);
            }

            return;
        }

        // Overflow checks and division preconditions have already been proved
        // for the input domain. The instruction checker will verify the result.
        int result = Push(wide);
        switch (op)
        {
            case Add or Add_ovf or Add_ovf_un:
                _code.Add(wide, result, left, right);
                break;
            case Sub or Sub_ovf or Sub_ovf_un:
                _code.Subtract(wide, result, left, right);
                break;
            case Mul or Mul_ovf or Mul_ovf_un:
                _code.Multiply(wide, result, left, right);
                break;
            case Div or Div_un:
                _code.Divide(wide, result, left, right, op == Div);
                break;
            case Rem or Rem_un:
                _code.Divide(wide, Scratch, left, right, op == Rem);
                _code.Multiply(wide, Scratch, Scratch, right);
                _code.Subtract(wide, result, left, Scratch);
                break;
            case And:
                _code.And(wide, result, left, right);
                break;
            case Or:
                _code.Or(wide, result, left, right);
                break;
            case Xor:
                _code.Xor(wide, result, left, right);
                break;
            case Shl:
                _code.ShiftLeft(wide, result, left, right);
                break;
            case Shr or Shr_un:
                _code.ShiftRight(wide, result, left, right, op == Shr);
                break;
            default:
                throw Unsupported($"Unsupported operation {op}.");
        }
    }

    private void Convert(ILOpCode op)
    {
        int source = PopSlot(out bool source64);
        int size = op switch
        {
            Conv_i1 or Conv_u1 or Conv_ovf_i1 or Conv_ovf_i1_un or Conv_ovf_u1 or Conv_ovf_u1_un => 8,
            Conv_i2 or Conv_u2 or Conv_ovf_i2 or Conv_ovf_i2_un or Conv_ovf_u2 or Conv_ovf_u2_un => 16,
            Conv_i4 or Conv_u4 or Conv_ovf_i4 or Conv_ovf_i4_un or Conv_ovf_u4 or Conv_ovf_u4_un => 32,
            Conv_i8 or Conv_u8 or Conv_ovf_i8 or Conv_ovf_i8_un or Conv_ovf_u8 or Conv_ovf_u8_un => 64,
            _ => throw Unsupported($"Unsupported conversion {op}.")
        };
        int result = Push(size == 64);
        if (size == 64 && !source64)
        {
            bool signExtend = op is Conv_i8 or Conv_ovf_i8 or Conv_ovf_u8;
            _code.Extend(true, result, source, 32, signExtend);
        }
        else if (size < 32)
        {
            bool signed = op is Conv_i1 or Conv_i2 or Conv_ovf_i1 or Conv_ovf_i1_un or Conv_ovf_i2 or Conv_ovf_i2_un;
            _code.Extend(false, result, source, size, signed);
        }
        else if (size == 32 && source64)
        {
            _code.Move(false, result, source);
        }
    }

    private void Intrinsic(int token)
    {
        (string name, CilSignature signature) = _image.ResolveMath(token, _method);
        bool wide = IsWide(signature.Result);
        bool signed = signature.Result is SignatureTypeCode.Int64 or SignatureTypeCode.Int32 or
            SignatureTypeCode.Int16 or SignatureTypeCode.SByte;
        Condition less = signed ? Condition.Less : Condition.Below;
        int last = PopSlot(out _);
        switch (name)
        {
            case "Min" or "Max" when signature.Parameters.Length == 2:
                int first = PopSlot(out _);
                _code.Compare(wide, first, last);
                _code.Select(wide, Push(wide), name == "Min" ? first : last, name == "Min" ? last : first, less);
                break;
            case "Clamp" when signature.Parameters.Length == 3:
                int minimum = PopSlot(out _);
                int value = PopSlot(out _);
                _code.Compare(wide, value, minimum);
                _code.Select(wide, value, minimum, value, less);
                _code.Compare(wide, value, last);
                _code.Select(wide, Push(wide), value, last, less);
                break;
            case "Abs" when signature.Parameters.Length == 1 && signed:
                _code.Subtract(wide, Scratch, Zero, last);
                _code.Compare(wide, last, Zero);
                _code.Select(wide, Push(wide), Scratch, last, less);
                break;
            default:
                throw Unsupported($"No native lowering for Math.{name}.");
        }
    }
}
