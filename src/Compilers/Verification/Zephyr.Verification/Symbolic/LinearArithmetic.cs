using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Microsoft.Z3;
using static Microsoft.Z3.Z3_decl_kind;

namespace Zephyr.Verification;

/// <summary>
/// Try a bounded linear integer problem before bit blasting. Every solution of
/// the bit-vector query extends to a solution here by assigning each opaque
/// term its signed value. Only UNSAT can be transferred back to the query.
/// </summary>
internal sealed class LinearArithmetic(Context context)
{
    private const int MaxTerms = 192;
    private readonly Dictionary<Expr, Expr> _terms = [];
    private readonly Dictionary<ArrayExpr, FuncDecl> _reads = [];
    private readonly List<BoolExpr> _bounds = [];
    private int _nextId;
    private int _operations;

    public static BoolExpr? Encode(BoolExpr assertion)
    {
        var problem = new LinearArithmetic(assertion.Context);
        BoolExpr predicate = problem.Predicate(assertion);
        if (problem._operations == 0 || problem._terms.Count > MaxTerms)
        {
            return null;
        }

        problem._bounds.Add(predicate);
        return problem._bounds.Count == 1 ? predicate : assertion.Context.MkAnd(problem._bounds);
    }

    private string Name() => "proof.linear." + (_nextId++).ToString(CultureInfo.InvariantCulture);

    private BoolExpr Predicate(BoolExpr condition)
    {
        if (_terms.TryGetValue(condition, out Expr? known))
        {
            return (BoolExpr)known;
        }

        // Reserve a place before descending so the budget also limits depth.
        _terms.Add(condition, condition);
        BoolExpr result = _terms.Count > MaxTerms || !condition.IsApp
            ? context.MkBoolConst(Name()) : Boolean(condition);
        _terms[condition] = result;
        return result;
    }

    private BoolExpr Boolean(BoolExpr condition)
    {
        Z3_decl_kind kind = condition.FuncDecl.DeclKind;
        Expr[] args = condition.Args;
        switch (kind)
        {
            case Z3_OP_TRUE or Z3_OP_FALSE:
                return condition;
            case Z3_OP_NOT:
                return context.MkNot(Predicate((BoolExpr)args[0]));
            case Z3_OP_AND or Z3_OP_OR:
                var terms = Array.ConvertAll(args, child => Predicate((BoolExpr)child));
                return kind == Z3_OP_AND ? context.MkAnd(terms) : context.MkOr(terms);
            case Z3_OP_IMPLIES:
                return context.MkImplies(Predicate((BoolExpr)args[0]), Predicate((BoolExpr)args[1]));
            case Z3_OP_ITE:
                return (BoolExpr)context.MkITE(Predicate((BoolExpr)args[0]),
                    Predicate((BoolExpr)args[1]), Predicate((BoolExpr)args[2]));
            case Z3_OP_EQ or Z3_OP_IFF when args is [BoolExpr lhs, BoolExpr rhs]:
                return context.MkEq(Predicate(lhs), Predicate(rhs));
        }

        if (args is [BitVecExpr x, BitVecExpr y] && x.SortSize == y.SortSize)
        {
            bool unsigned = kind is Z3_OP_ULT or Z3_OP_ULEQ or Z3_OP_UGT or Z3_OP_UGEQ;
            IntExpr left = unsigned ? Unsigned(x) : Signed(x);
            IntExpr right = unsigned ? Unsigned(y) : Signed(y);
            return kind switch
            {
                Z3_OP_EQ => context.MkEq(left, right),
                Z3_OP_SLT or Z3_OP_ULT => context.MkLt(left, right),
                Z3_OP_SLEQ or Z3_OP_ULEQ => context.MkLe(left, right),
                Z3_OP_SGT or Z3_OP_UGT => context.MkGt(left, right),
                Z3_OP_SGEQ or Z3_OP_UGEQ => context.MkGe(left, right),
                _ => context.MkBoolConst(Name())
            };
        }

        return context.MkBoolConst(Name());
    }

    private IntExpr Unsigned(BitVecExpr value)
    {
        IntExpr signed = Signed(value);
        return (IntExpr)context.MkITE(context.MkLt(signed, context.MkInt(0)),
            context.MkAdd(signed, Number(Modulus(value))), signed);
    }

    private IntExpr Signed(BitVecExpr value)
    {
        if (_terms.TryGetValue(value, out Expr? known))
        {
            return (IntExpr)known;
        }

        _terms.Add(value, value);
        // Z3 numeral ASTs are distinct from applications.
        IntExpr result = _terms.Count > MaxTerms || value is not BitVecNum && !value.IsApp
            ? Opaque(value) : Translate(value);
        _terms[value] = result;
        return result;
    }

    private IntExpr Translate(BitVecExpr value)
    {
        if (value is BitVecNum number)
        {
            BigInteger modulus = Modulus(value);
            BigInteger bits = number.BigInteger;
            return Number(bits >= modulus / 2 ? bits - modulus : bits);
        }

        Z3_decl_kind kind = value.FuncDecl.DeclKind;
        Expr[] args = value.Args;
        switch (kind)
        {
            case Z3_OP_SELECT when args is [ArrayExpr array, BitVecExpr index]:
                // A single function per array preserves equal reads at
                // arithmetically equivalent offsets. Different stores remain
                // independent even when the full theory could equate them.
                if (!_reads.TryGetValue(array, out FuncDecl? read))
                {
                    read = context.MkFuncDecl(Name(), context.IntSort, context.IntSort);
                    _reads.Add(array, read);
                }

                return Bounded((IntExpr)read.Apply(Signed(index)), value);
            case Z3_OP_ITE:
                return (IntExpr)context.MkITE(Predicate((BoolExpr)args[0]),
                    Signed((BitVecExpr)args[1]), Signed((BitVecExpr)args[2]));
            case Z3_OP_SIGN_EXT:
                return Signed((BitVecExpr)args[0]);
            case Z3_OP_ZERO_EXT when value.SortSize > ((BitVecExpr)args[0]).SortSize:
                return Unsigned((BitVecExpr)args[0]);
            case Z3_OP_BNEG:
                return WrapOnce(context.MkUnaryMinus(Signed((BitVecExpr)args[0])), value);
            case Z3_OP_BNOT:
                // The signed range is closed under x -> -1 - x.
                _operations++;
                return (IntExpr)context.MkSub(Number(-1), Signed((BitVecExpr)args[0]));
            case Z3_OP_CONCAT when args is [BitVecExpr high, BitVecExpr low]:
                _operations++;
                return (IntExpr)context.MkAdd(context.MkMul(Signed(high), Number(Modulus(low))), Unsigned(low));
            case Z3_OP_EXTRACT:
                int start = value.FuncDecl.Parameters[1].Int;
                IntExpr shifted = FloorShift(Signed((BitVecExpr)args[0]), start);
                return Residue(shifted, value);
            case Z3_OP_BMUL when args is [BitVecExpr a, BitVecExpr b] && (a is BitVecNum || b is BitVecNum):
                // Simplification rewrites subtraction into addition and
                // multiplication by the all-ones bit pattern.
                if (a is BitVecNum factor && factor.BigInteger == Modulus(a) - 1)
                {
                    return WrapOnce(context.MkUnaryMinus(Signed(b)), value);
                }

                // The factor may itself stand for a negative signed value.
                // Either representative gives the same modular product.
                return Residue(context.MkMul(Signed(a), Signed(b)), value);
            case Z3_OP_BSHL or Z3_OP_BASHR or Z3_OP_BLSHR when
                args is [BitVecExpr input, BitVecExpr amount] && ConstantShift(amount) is BitVecNum distance:
                return Shift(kind, input, distance);
            case Z3_OP_BADD when args.Length is >= 2 and <= MaxTerms:
                // Simplification can flatten a nested sum. Reduce modulo
                // the original width after each pair, including each carry.
                IntExpr sum = Signed((BitVecExpr)args[0]);
                for (int i = 1; i < args.Length; i++)
                {
                    sum = WrapOnce(context.MkAdd(sum, Signed((BitVecExpr)args[i])), value);
                }

                return sum;
            case Z3_OP_BSUB when args is [BitVecExpr x, BitVecExpr y]:
                return WrapOnce(context.MkSub(Signed(x), Signed(y)), value);
            default:
                return Opaque(value);
        }
    }

    private static BitVecNum? ConstantShift(BitVecExpr amount)
    {
        // C# masks a shift count to the operand's width. Recognize the
        // masked literal without simplifying an arbitrary symbolic subtree.
        if (amount is BitVecNum literal)
        {
            return literal;
        }

        return amount.IsApp && amount.FuncDecl.DeclKind == Z3_OP_BAND &&
            amount.Args is [BitVecNum, BitVecNum] ? amount.Simplify() as BitVecNum : null;
    }

    private IntExpr Shift(Z3_decl_kind kind, BitVecExpr input, BitVecNum distance)
    {
        int count = (int)BigInteger.Min(distance.BigInteger, input.SortSize);
        if (count == 0)
        {
            return Signed(input);
        }

        if (kind == Z3_OP_BSHL)
        {
            return Residue(context.MkMul(Signed(input), Number(BigInteger.One << count)), input);
        }

        // Division by a positive integer in SMT-LIB rounds down. Logical
        // shifts use the unsigned representative and clear the sign bit.
        _operations++;
        return FloorShift(kind == Z3_OP_BASHR ? Signed(input) : Unsigned(input), count);
    }

    private IntExpr FloorShift(IntExpr input, int bits) =>
        bits == 0 ? input : (IntExpr)context.MkDiv(input, Number(BigInteger.One << bits));

    // Products and narrowing conversions can cross the wrapping boundary
    // many times. The signed representative is uniquely determined by the
    // range constraints and raw = representative + quotient * 2^width.
    private IntExpr Residue(ArithExpr raw, BitVecExpr width)
    {
        _operations++;
        IntExpr representative = Opaque(width);
        IntExpr quotient = context.MkIntConst(Name());
        _bounds.Add(context.MkEq(raw, context.MkAdd(representative, context.MkMul(quotient, Number(Modulus(width))))));
        return representative;
    }

    private IntExpr Opaque(BitVecExpr value) => Bounded(context.MkIntConst(Name()), value);

    private IntExpr Bounded(IntExpr variable, BitVecExpr value)
    {
        BigInteger half = Modulus(value) / 2;
        _bounds.Add(context.MkLe(Number(-half), variable));
        _bounds.Add(context.MkLt(variable, Number(half)));
        return variable;
    }

    // For two w-bit signed operands, a binary sum or difference is in
    // [-2^w, 2^w). One correction by 2^w always yields the signed residue.
    // Do not apply this rule to arbitrary products, n-ary sums or truncation.
    private IntExpr WrapOnce(ArithExpr raw, BitVecExpr result)
    {
        _operations++;
        BigInteger modulus = Modulus(result);
        IntNum step = Number(modulus);
        return (IntExpr)context.MkITE(context.MkLt(raw, Number(-modulus / 2)), context.MkAdd(raw, step),
            context.MkITE(context.MkGe(raw, Number(modulus / 2)), context.MkSub(raw, step), raw));
    }

    private static BigInteger Modulus(BitVecExpr value) => BigInteger.One << checked((int)value.SortSize);

    private IntNum Number(BigInteger value) => context.MkInt(value.ToString(CultureInfo.InvariantCulture));
}
