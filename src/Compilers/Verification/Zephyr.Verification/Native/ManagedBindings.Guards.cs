using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;

namespace Zephyr.Verification;

internal sealed partial class ManagedBindings
{
    private IEnumerable<string> Preconditions(MethodContract method,
        IReadOnlyDictionary<IMethodSymbol, MethodContract> contracts)
    {
        foreach (IParameterSymbol parameter in method.ExclusiveParameters)
        {
            var span = (INamedTypeSymbol)parameter.Type;
            foreach (IParameterSymbol other in method.Symbol.Parameters)
            {
                if (other.Type is INamedTypeSymbol { Arity: 1 } && parameter.Ordinal != other.Ordinal &&
                    (other.Ordinal > parameter.Ordinal || !MethodContract.IsExclusive(other)))
                {
                    yield return Disjoint(span.TypeArguments[0], $"arg{parameter.Ordinal}", $"arg{other.Ordinal}");
                }
            }
        }

        foreach (Clause clause in method.OfKind("Requires"))
        {
            if (clause.Expression.ConstantValue is not { HasValue: true, Value: true })
            {
                yield return Render(clause.Expression);
            }
        }

        // Render only supported bound operations. In particular, never copy a
        // using directive, an unbound name or a source token into executable code.
        string Render(IOperation node)
        {
            if (node.ConstantValue is { HasValue: true, Value: { } constant })
            {
                if (constant is bool boolean)
                {
                    return boolean ? "true" : "false";
                }

                if (node.Type is { } type && Word.From(type) is { } word)
                {
                    if (type.SpecialType == SpecialType.System_Int32)
                    {
                        return ((int)constant).ToString(CultureInfo.InvariantCulture);
                    }

                    ulong bits = word.Signed ? unchecked((ulong)Convert.ToInt64(constant, CultureInfo.InvariantCulture))
                        : Convert.ToUInt64(constant, CultureInfo.InvariantCulture);
                    return $"unchecked(({Display(type)})0x{bits:X}UL)";
                }
            }

            switch (node)
            {
                case IParameterReferenceOperation reference when
                    SymbolEqualityComparer.Default.Equals(reference.Parameter.ContainingSymbol, method.Symbol):
                    return $"arg{reference.Parameter.Ordinal}";
                case IParenthesizedOperation parentheses:
                    return Render(parentheses.Operand);
                case IUtf8StringOperation literal:
                    return SyntaxFactory.Literal(literal.Value).Text + "u8";
                case IFieldReferenceOperation { Instance: { Type: { IsTupleType: true } } receiver } field:
                    return $"({Render(receiver)}).Item{MethodVerifier.TupleFieldIndex(field) + 1}";
                case IPropertyReferenceOperation { Instance: { } record } member
                    when ProductShape.Get(record.Type) is { IsRecord: true } shape:
                    return $"({Render(record)}).@{shape.Fields[MethodVerifier.RecordIndex(member)].Name}";
                case IObjectCreationOperation { Type: { } type } creation when ProductShape.Get(type) is { IsRecord: true }:
                    var values = creation.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(a => Render(a.Value));
                    return $"new {Display(type)}({string.Join(", ", values)})" +
                        (creation.Initializer == null ? "" : Initializer(creation.Initializer));
                case IWithOperation copy when ProductShape.Get(copy.Type) is { IsRecord: true }:
                    // "(arg) with" is ambiguous with a cast of an identifier
                    // named 'with'. Render already groups compound operands.
                    return $"({Render(copy.Operand)} with{Initializer(copy.Initializer)})";
                case ITupleOperation tuple:
                    return "(" + string.Join(", ", tuple.Elements.Select(Render)) + ")";
                case ITupleBinaryOperation comparison when comparison.OperatorKind is
                    BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals:
                    string equality = comparison.OperatorKind == BinaryOperatorKind.Equals ? "==" : "!=";
                    return $"({Render(comparison.LeftOperand)} {equality} {Render(comparison.RightOperand)})";
                case IDefaultValueOperation { Type: { } empty } when ProductShape.IsProduct(empty):
                    return $"default({Display(empty)})";
                case IConversionOperation conversion when conversion.Conversion.IsIdentity ||
                    ProductShape.IsProduct(conversion.Type) &&
                    SymbolEqualityComparer.Default.Equals(conversion.Type, conversion.Operand.Type):
                    return Render(conversion.Operand);
                case IConversionOperation { Type: { IsTupleType: true } targetTuple } conversion:
                    return Checked(MethodContract.IsCheckedConversion(conversion), $"({Display(targetTuple)})({Render(conversion.Operand)})");
                case IConversionOperation { Type: { } to } conversion
                    when Word.From(to) != null || to is INamedTypeSymbol { Name: "ReadOnlySpan" }:
                    return Checked(MethodContract.IsCheckedConversion(conversion), $"({Display(to)})({Render(conversion.Operand)})");
                case IUnaryOperation unary:
                    string op = unary.OperatorKind switch
                    {
                        UnaryOperatorKind.Not => "!",
                        UnaryOperatorKind.BitwiseNegation => "~",
                        UnaryOperatorKind.Minus => "-",
                        UnaryOperatorKind.Plus => "+",
                        _ => throw Unsupported(node)
                    };
                    return Checked(unary.IsChecked, op + "(" + Render(unary.Operand) + ")");
                case IBinaryOperation binary:
                    string expression = Render(binary.LeftOperand) + " " + Operator(binary) + " " + Render(binary.RightOperand);
                    return binary.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply
                        ? Checked(binary.IsChecked, expression) : "(" + expression + ")";
                case IConditionalOperation { WhenFalse: { } no } choice:
                    return $"({Render(choice.Condition)} ? {Render(choice.WhenTrue)} : {Render(no)})";
                case IPropertyReferenceOperation { Instance: { } view, Property.IsIndexer: true, Arguments: [var index] }:
                    return $"({Render(view)})[{Render(index.Value)}]";
                case IPropertyReferenceOperation { Instance: { } view, Property.Name: "Length" or "IsEmpty" } property:
                    return $"({Render(view)}).{property.Property.Name}";
                case IImplicitIndexerReferenceOperation indexer:
                    return $"({Render(indexer.Instance)})[{Index(indexer.Argument)}]";
                case IInvocationOperation guard when MethodContract.IsMarker(guard.TargetMethod) &&
                    SpanGuard.TryRender(guard, Render) is { } search:
                    return $"({search})";
                case IInvocationOperation call:
                    IMethodSymbol target = call.TargetMethod;
                    string[] arguments = call.Arguments.OrderBy(a => a.Parameter!.Ordinal).Select(a => Render(a.Value)).ToArray();
                    string list = string.Join(", ", arguments);
                    if (call.Instance != null && target.Name == "Equals" && ProductShape.Get(target.ContainingType) is { IsRecord: true })
                    {
                        return $"({Render(call.Instance)}).Equals({list})";
                    }

                    if (contracts.TryGetValue(target, out MethodContract? model) && model.IsModel)
                    {
                        return $"@{MethodName(model)}({list})";
                    }

                    if (MethodContract.IsMarker(target) && target.Name == "Disjoint")
                    {
                        return Disjoint(target.TypeArguments[0], arguments[0], arguments[1]);
                    }

                    if (MethodContract.IsFrameworkType(target.ContainingType))
                    {
                        if (BinaryPrimitive.Resolve(target) is { Operation: BinaryOperation.Read or BinaryOperation.Reverse })
                        {
                            return $"global::System.Buffers.Binary.BinaryPrimitives.{target.Name}({list})";
                        }

                        if (SpanComparison.Resolve(target) != null || SpanSearch.Resolve(target) != null)
                        {
                            return $"global::System.MemoryExtensions.{target.Name}<{Display(target.TypeArguments[0])}>({list})";
                        }

                        if (target.ContainingType.ToDisplayString() == "System.Math" &&
                            target.Name is "Min" or "Max" or "Clamp" or "Abs")
                        {
                            return $"global::System.Math.{target.Name}({list})";
                        }

                        if (target.Name == "Slice" && call.Instance != null)
                        {
                            return $"({Render(call.Instance)}).Slice({list})";
                        }
                    }

                    break;
            }

            throw Unsupported(node);
        }

        string Initializer(IObjectOrCollectionInitializerOperation init) =>
            " { " + string.Join(", ", init.Initializers.Select(update =>
                update is ISimpleAssignmentOperation { Target: IPropertyReferenceOperation field } store
                    ? $"@{field.Property.Name} = {Render(store.Value)}" : throw Unsupported(update))) + " }";

        string Index(IOperation? operand) => operand switch
        {
            null => "",
            IRangeOperation range => Index(range.LeftOperand) + ".." + Index(range.RightOperand),
            IConversionOperation conversion when conversion.Type?.ToDisplayString() == "System.Index" =>
                Render(conversion.Operand),
            IUnaryOperation { OperatorKind: UnaryOperatorKind.Hat } fromEnd => "^(" + Render(fromEnd.Operand) + ")",
            _ => Render(operand)
        };
    }

    private static string Checked(bool enabled, string value) =>
        (enabled ? "checked(" : "unchecked(") + value + ")";

    private string Disjoint(ITypeSymbol element, string first, string second) =>
        $"!global::System.MemoryExtensions.Overlaps<{Display(element)}>({first}, {second})";

    private static string Operator(IBinaryOperation binary) => binary.OperatorKind switch
    {
        BinaryOperatorKind.Equals => "==",
        BinaryOperatorKind.NotEquals => "!=",
        BinaryOperatorKind.LessThan => "<",
        BinaryOperatorKind.LessThanOrEqual => "<=",
        BinaryOperatorKind.GreaterThan => ">",
        BinaryOperatorKind.GreaterThanOrEqual => ">=",
        BinaryOperatorKind.ConditionalAnd => "&&",
        BinaryOperatorKind.ConditionalOr => "||",
        BinaryOperatorKind.And => "&",
        BinaryOperatorKind.Or => "|",
        BinaryOperatorKind.ExclusiveOr => "^",
        BinaryOperatorKind.LeftShift => "<<",
        BinaryOperatorKind.RightShift => ">>",
        BinaryOperatorKind.UnsignedRightShift => ">>>",
        BinaryOperatorKind.Add => "+",
        BinaryOperatorKind.Subtract => "-",
        BinaryOperatorKind.Multiply => "*",
        BinaryOperatorKind.Divide => "/",
        BinaryOperatorKind.Remainder => "%",
        _ => throw Unsupported(binary)
    };

    private static VerificationFailure Unsupported(IOperation operation) =>
        new("ZPH5004", "This precondition cannot be translated to a managed native binding.",
            operation.Syntax.GetLocation(), "Use an executable scalar, tuple, record or span predicate, or omit --bindings.");
}
