using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Zephyr;

// Shared by the C# entry point generator and native bindings. Only replace
// a logical predicate with an executable search when the keys can safely
// be evaluated once, including on an empty span. Both generated guards
// are checked against the original quantified domain by the verifier.
internal static class SpanGuard
{
    public static string? TryRender(IInvocationOperation call, Func<IOperation, string> render)
    {
        IMethodSymbol method = call.TargetMethod;
        if (method.Name is not ("AllEqual" or "ForAll" or "Exists") ||
            method.Arity != 1 || Bounds(method.TypeArguments[0].SpecialType) is not { } bounds ||
            call.Arguments.Length != 2 || call.Arguments[0].Parameter?.Ordinal != 0 || call.Arguments[1].Parameter?.Ordinal != 1)
        {
            return null;
        }

        ITypeSymbol element = method.TypeArguments[0];
        IArgumentOperation view = call.Arguments[0], predicate = call.Arguments[1];
        string type = element.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        bool universal = method.Name != "Exists";
        bool outside = false;
        bool range = false;
        var keys = new List<string>();
        if (method.Name == "AllEqual")
        {
            if (Key(predicate.Value) is not { } value)
            {
                return null;
            }

            keys.Add(value);
        }
        else
        {
            if (predicate.Value is not IDelegateCreationOperation
                {
                    Target: IAnonymousFunctionOperation { Symbol.Parameters.Length: 1, Body.Operations.Length: 1 } lambda
                } || lambda.Body.Operations[0] is not IReturnOperation { ReturnedValue: { } body } ||
                !TryMatch(body, lambda.Symbol.Parameters[0], Key, keys, out outside, out range))
            {
                return null;
            }
        }

        // ForAll(P) is the absence of a counterexample. For Exists(P)
        // look directly for a matching element.
        bool except = universal != outside;
        string name = except ? "ContainsAnyExcept" : keys.Count > 1 ? "ContainsAny" : "Contains";
        string input = render(view.Value);
        string search = $"global::System.MemoryExtensions.{name}{(range ? "InRange" : "")}<{type}>({input}, {string.Join(", ", keys)})";
        if (range)
        {
            // The mathematical interval is empty for reversed endpoints.
            // Avoid executing a framework range search in that case.
            string reversed = except ? $"!((global::System.ReadOnlySpan<{type}>)({input})).IsEmpty" : "false";
            search = $"({keys[0]} <= {keys[1]} ? {search} : {reversed})";
        }

        return universal ? "!" + search : search;

        string? Key(IOperation operand)
        {
            operand = Unwrap(operand);
            if (operand is IParameterReferenceOperation parameter &&
                parameter.Parameter.ContainingSymbol is IMethodSymbol { MethodKind: not MethodKind.AnonymousFunction } &&
                SymbolEqualityComparer.Default.Equals(parameter.Type, element))
            {
                return render(parameter);
            }

            if (operand.ConstantValue is not { HasValue: true, Value: { } constant } ||
                operand.Type == null || Bounds(operand.Type.SpecialType) == null)
            {
                return null;
            }

            decimal number = constant is char c ? c : Convert.ToDecimal(constant, CultureInfo.InvariantCulture);
            return number >= bounds.Min && number <= bounds.Max
                ? $"({type})({number.ToString(CultureInfo.InvariantCulture)})" : null;
        }
    }

    private static bool TryMatch(IOperation body, IParameterSymbol item, Func<IOperation, string?> key,
        List<string> keys, out bool outside, out bool range)
    {
        outside = false;
        range = false;
        if (Unwrap(body) is not IBinaryOperation { OperatorMethod: null, IsLifted: false } root)
        {
            return false;
        }

        if (root.OperatorKind is BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr &&
            Comparison(root.LeftOperand) is { } left && Comparison(root.RightOperand) is { } right)
        {
            // Accept either order of the two bounds, and either position
            // of the lambda parameter within each comparison.
            bool inner = root.OperatorKind == BinaryOperatorKind.ConditionalAnd;
            BinaryOperatorKind first = inner ? BinaryOperatorKind.GreaterThanOrEqual : BinaryOperatorKind.LessThan;
            BinaryOperatorKind second = inner ? BinaryOperatorKind.LessThanOrEqual : BinaryOperatorKind.GreaterThan;
            if (left.Kind == second)
            {
                (left, right) = (right, left);
            }

            if (left.Kind == first && right.Kind == second)
            {
                keys.Add(left.Key);
                keys.Add(right.Key);
                outside = !inner;
                range = true;
                return true;
            }
        }

        outside = root.OperatorKind is BinaryOperatorKind.NotEquals or BinaryOperatorKind.ConditionalAnd;
        BinaryOperatorKind join = outside ? BinaryOperatorKind.ConditionalAnd : BinaryOperatorKind.ConditionalOr;
        BinaryOperatorKind test = outside ? BinaryOperatorKind.NotEquals : BinaryOperatorKind.Equals;
        return Collect(root, 0);

        bool Collect(IOperation operation, int depth)
        {
            if (keys.Count == 3 || depth > 2)
            {
                return false;
            }

            if (Unwrap(operation) is IBinaryOperation { OperatorMethod: null } binary && binary.OperatorKind == join)
            {
                return Collect(binary.LeftOperand, depth + 1) && Collect(binary.RightOperand, depth + 1);
            }

            if (Comparison(operation) is not { } comparison || comparison.Kind != test)
            {
                return false;
            }

            keys.Add(comparison.Key);
            return true;
        }

        (BinaryOperatorKind Kind, string Key)? Comparison(IOperation operation)
        {
            if (Unwrap(operation) is not IBinaryOperation { OperatorMethod: null, IsLifted: false } binary)
            {
                return null;
            }

            bool IsItem(IOperation value) => Unwrap(value) is IParameterReferenceOperation reference &&
                SymbolEqualityComparer.Default.Equals(reference.Parameter, item);
            if (IsItem(binary.LeftOperand) && key(binary.RightOperand) is { } right)
            {
                return (binary.OperatorKind, right);
            }

            if (!IsItem(binary.RightOperand) || key(binary.LeftOperand) is not { } left)
            {
                return null;
            }

            return (binary.OperatorKind switch
            {
                BinaryOperatorKind.LessThan => BinaryOperatorKind.GreaterThan,
                BinaryOperatorKind.GreaterThan => BinaryOperatorKind.LessThan,
                BinaryOperatorKind.LessThanOrEqual => BinaryOperatorKind.GreaterThanOrEqual,
                BinaryOperatorKind.GreaterThanOrEqual => BinaryOperatorKind.LessThanOrEqual,
                _ => binary.OperatorKind
            }, left);
        }
    }

    // Built-in implicit promotions between the supported integers preserve
    // the mathematical value. A narrowing cast in a predicate does not.
    private static IOperation Unwrap(IOperation value)
    {
        while (value is IConversionOperation { IsImplicit: true, OperatorMethod: null, Type: { } type } conversion &&
            Bounds(type.SpecialType) != null)
        {
            value = conversion.Operand;
        }

        return value;
    }

    private static (decimal Min, decimal Max)? Bounds(SpecialType type) => type switch
    {
        SpecialType.System_SByte => (sbyte.MinValue, sbyte.MaxValue),
        SpecialType.System_Byte => (byte.MinValue, byte.MaxValue),
        SpecialType.System_Int16 => (short.MinValue, short.MaxValue),
        SpecialType.System_UInt16 or SpecialType.System_Char => (ushort.MinValue, ushort.MaxValue),
        SpecialType.System_Int32 => (int.MinValue, int.MaxValue),
        SpecialType.System_UInt32 => (uint.MinValue, uint.MaxValue),
        SpecialType.System_Int64 => (long.MinValue, long.MaxValue),
        SpecialType.System_UInt64 => (ulong.MinValue, ulong.MaxValue),
        _ => null
    };
}
