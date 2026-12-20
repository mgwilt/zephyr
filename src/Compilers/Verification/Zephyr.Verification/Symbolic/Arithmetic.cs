using System;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Z3;
using static Microsoft.CodeAnalysis.Operations.BinaryOperatorKind;

namespace Zephyr.Verification;

/// <summary>Exact, fixed-width operations shared by source and emitted-code verification.</summary>
internal sealed class Arithmetic(Prover prover)
{
    private Context Z => prover.Context;

    public Value Constant(object value, Word word)
    {
        ulong bits = value switch
        {
            char ch => ch,
            ulong n => n,
            _ => unchecked((ulong)System.Convert.ToInt64(value, CultureInfo.InvariantCulture))
        };
        if (word.Width < 64)
        {
            bits &= (1UL << (int)word.Width) - 1;
        }

        return Value.Number(Z.MkBV(bits, word.Width), word);
    }

    public BitVecExpr Resize(BitVecExpr input, bool signed, uint width)
    {
        if (input.SortSize == width)
        {
            return input;
        }

        if (input.SortSize > width)
        {
            // A 32-bit write zeroes the high half of a native register.
            // Reading its low half recovers the exact original expression.
            // Keep additions visible to the certificate checker's modular
            // cancellation rule. Never move a resize through arithmetic.
            if (input.IsApp && input.FuncDecl.DeclKind is Z3_decl_kind.Z3_OP_ZERO_EXT or
                Z3_decl_kind.Z3_OP_SIGN_EXT or Z3_decl_kind.Z3_OP_CONCAT &&
                input.Args[^1] is BitVecExpr low && low.SortSize == width)
            {
                return low;
            }

            return Z.MkExtract(width - 1, 0, input);
        }

        return signed ? Z.MkSignExt(width - input.SortSize, input) : Z.MkZeroExt(width - input.SortSize, input);
    }

    public Value Convert(State state, Value input, Word type, bool isChecked, Location location)
    {
        BitVecExpr result = Extend(input, type.Width);
        if (isChecked && type != input.Word)
        {
            uint wide = Math.Max(type.Width, input.Word.Width) + 1;
            CheckOverflow(state, Z.MkEq(Resize(input.Bits, input.Word.Signed, wide), Resize(result, type.Signed, wide)), location);
        }

        return Value.Number(result, type);
    }

    // Checked arithmetic has already proved the widened expression equal to
    // the sign/zero extension of its machine result on this path. Preserve it
    // on the value only. Reusing it by expression identity across paths would
    // incorrectly give the same fact to an unchecked operation.
    private BitVecExpr Extend(Value input, uint width) =>
        Resize(width > input.Word.Width ? input.Exact ?? input.Bits : input.Bits, input.Word.Signed, width);

    // A checked alternative is exact only on the path that selected it.
    // Guard its wider term with the same choice as the machine-width value.
    public Value Select(BoolExpr condition, Value yes, Value no)
    {
        Expr choice = Z.MkITE(condition, yes.Scalar!, no.Scalar!);
        if (yes.Exact == null && no.Exact == null)
        {
            return new Value(choice, yes.Type);
        }

        uint width = yes.Word.Width * 2;
        return new Value(choice, yes.Type,
            Exact: (BitVecExpr)Z.MkITE(condition, Extend(yes, width), Extend(no, width)));
    }

    public Value Negate(State state, Value value, bool isChecked, Location location) =>
        Binary(state, Subtract, Constant(0, value.Word), value, isChecked, location);

    public Value Binary(State state, BinaryOperatorKind op, Value left, Value right, bool isChecked, Location location)
    {
        if (left.Scalar is BoolExpr x && right.Scalar is BoolExpr y)
        {
            return Value.Boolean(op switch
            {
                BinaryOperatorKind.Equals => Z.MkEq(x, y),
                NotEquals or ExclusiveOr => Z.MkXor(x, y),
                And or ConditionalAnd => Z.MkAnd(x, y),
                Or or ConditionalOr => Z.MkOr(x, y),
                _ => throw Unsupported(op, location)
            });
        }

        if (left.Type is not { } type || right.Type is null)
        {
            throw Unsupported(op, location);
        }

        BitVecExpr a = left.Bits;
        BitVecExpr b = right.Bits;
        bool signed = type.Signed;
        if (op is LeftShift or RightShift or UnsignedRightShift)
        {
            uint width = Math.Max(type.Width, 32);
            BitVecExpr shift = Z.MkBVAND(Resize(b, false, width), Z.MkBV(width - 1, width));
            BitVecExpr operand = Resize(a, signed, width);
            BitVecExpr result = op switch
            {
                LeftShift => Z.MkBVSHL(operand, shift),
                RightShift when signed => Z.MkBVASHR(operand, shift),
                _ => Z.MkBVLSHR(operand, shift)
            };
            return Value.Number(Resize(result, signed, type.Width), type);
        }

        if (a.SortSize != b.SortSize)
        {
            throw Unsupported(op, location);
        }

        if (op is Divide or Remainder)
        {
            prover.Prove(state, Z.MkNot(Z.MkEq(b, Z.MkBV(0, type.Width))), "ZPH2004",
                "The divisor can be zero.", location, "Check for zero before dividing or prove a nonzero divisor.");
            if (signed)
            {
                BitVecExpr minimum = Z.MkBV(1UL << (int)(type.Width - 1), type.Width);
                BoolExpr traps = Z.MkAnd(Z.MkEq(a, minimum), Z.MkEq(b, Constant(-1, type).Bits));
                prover.Prove(state, Z.MkNot(traps), "ZPH2003", "Signed division can overflow.", location,
                    "Handle the minimum signed integer divided by -1.");
            }
        }

        if (op is Add or Subtract or Multiply)
        {
            BitVecExpr result = Compute(a, b, op);
            if (isChecked)
            {
                uint width = type.Width * 2;
                BitVecExpr exact = Compute(Extend(left, width), Extend(right, width), op);
                BoolExpr fits = op == Subtract ? SubtractionFits(a, b, signed) : Z.MkEq(exact, Resize(result, signed, width));
                CheckOverflow(state, fits, location);
                return new Value(result, type, Exact: exact);
            }

            return Value.Number(result, type);
        }

        return op switch
        {
            BinaryOperatorKind.Equals => Value.Boolean(Z.MkEq(a, b)),
            NotEquals => Value.Boolean(Z.MkNot(Z.MkEq(a, b))),
            LessThan => Value.Boolean(signed ? Z.MkBVSLT(a, b) : Z.MkBVULT(a, b)),
            LessThanOrEqual => Value.Boolean(signed ? Z.MkBVSLE(a, b) : Z.MkBVULE(a, b)),
            GreaterThan => Value.Boolean(signed ? Z.MkBVSGT(a, b) : Z.MkBVUGT(a, b)),
            GreaterThanOrEqual => Value.Boolean(signed ? Z.MkBVSGE(a, b) : Z.MkBVUGE(a, b)),
            Divide => Value.Number(signed ? Z.MkBVSDiv(a, b) : Z.MkBVUDiv(a, b), type),
            Remainder => Value.Number(signed ? Z.MkBVSRem(a, b) : Z.MkBVURem(a, b), type),
            And => Value.Number(Z.MkBVAND(a, b), type),
            Or => Value.Number(Z.MkBVOR(a, b), type),
            ExclusiveOr => Value.Number(Z.MkBVXOR(a, b), type),
            _ => throw Unsupported(op, location)
        };
    }

    private BitVecExpr Compute(BitVecExpr a, BitVecExpr b, BinaryOperatorKind op) => op switch
    {
        Add => Z.MkBVAdd(a, b),
        Subtract => Z.MkBVSub(a, b),
        Multiply => Z.MkBVMul(a, b),
        _ => throw new ArgumentOutOfRangeException(nameof(op))
    };

    // Subtracting operands of the same sign cannot overflow. For opposite
    // signs, a representable difference has the sign of the minuend. This
    // lets range invariants discharge the check without expanding earlier
    // accumulator updates into a second, wider subtraction.
    internal static BoolExpr SubtractionFits(BitVecExpr a, BitVecExpr b, bool signed)
    {
        Context context = a.Context;
        if (!signed)
        {
            return context.MkBVUGE(a, b);
        }

        BitVecNum zero = context.MkBV(0, a.SortSize);
        BoolExpr negative = context.MkBVSLT(a, zero);
        return context.MkOr(context.MkEq(negative, context.MkBVSLT(b, zero)),
            context.MkEq(negative, context.MkBVSLT(context.MkBVSub(a, b), zero)));
    }

    private void CheckOverflow(State state, BoolExpr fits, Location location) =>
        prover.Prove(state, fits, "ZPH2003", "Checked arithmetic or a conversion can overflow.",
            location, "Use a wider intermediate or establish representable bounds before this operation.");

    private static VerificationFailure Unsupported(BinaryOperatorKind op, Location location) =>
        new("ZPH1002", $"The operand types for '{op}' are unsupported.", location);
}
