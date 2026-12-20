using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Zephyr.Verification;

internal sealed partial class BindingValidator
{
    private void CheckCall(MethodContract method, IMethodSymbol import, Dictionary<int, ILocalSymbol> pins,
        SyntaxList<StatementSyntax> statements, int position)
    {
        IInvocationOperation? call = null;
        if (ProductShape.Get(method.Symbol.ReturnType) is { } product)
        {
            if (position + 2 == statements.Count &&
                statements[position] is LocalDeclarationStatementSyntax { Declaration.Variables: [var variable] } &&
                variable.Initializer?.Value is { } expression &&
                _model.GetDeclaredSymbol(variable, _cancellation) is ILocalSymbol local &&
                SymbolEqualityComparer.Default.Equals(import.ReturnType, local.Type) &&
                statements[position + 1] is ReturnStatementSyntax exit &&
                _model.GetOperation(exit, _cancellation) is IReturnOperation { ReturnedValue: { } returned } &&
                MatchesResult(returned, local, product))
            {
                call = _model.GetOperation(expression, _cancellation) as IInvocationOperation;
            }
        }
        else if (position + 1 == statements.Count)
        {
            IOperation? operation = _model.GetOperation(statements[position], _cancellation);
            call = operation switch
            {
                IExpressionStatementOperation { Operation: IInvocationOperation action } when method.Symbol.ReturnsVoid => action,
                IReturnOperation { ReturnedValue: { } result } when !method.Symbol.ReturnsVoid =>
                    FromAbi(result, method.Symbol.ReturnType) as IInvocationOperation,
                _ => null
            };
        }

        if (call == null || !SymbolEqualityComparer.Default.Equals(call.TargetMethod, import) ||
            !MatchesArguments(call, method.Symbol, pins))
        {
            throw Invalid(method, "The native call must forward each argument once and preserve the result.");
        }
    }

    private static bool MatchesResult(IOperation value, ILocalSymbol result, ProductShape product)
    {
        value = UnwrapIdentity(value);
        IOperation[] fields;
        if (value is IObjectCreationOperation { Initializer: null } creation && product.IsRecord &&
            creation.Arguments.Select((a, i) => a.Parameter?.Ordinal == i).All(inOrder => inOrder))
        {
            fields = [.. creation.Arguments.Select(a => a.Value)];
        }
        else if (value is ITupleOperation tuple && !product.IsRecord)
        {
            fields = [.. tuple.Elements];
        }
        else
        {
            return false;
        }

        if (fields.Length != product.Fields.Length)
        {
            return false;
        }

        for (int i = 0; i < fields.Length; i++)
        {
            if (FromAbi(fields[i], product.Fields[i].Type) is not IFieldReferenceOperation
                {
                    Instance: ILocalReferenceOperation local
                } field || !SymbolEqualityComparer.Default.Equals(local.Local, result) || field.Field.Name != "Item" + (i + 1))
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesArguments(IInvocationOperation call, IMethodSymbol method, Dictionary<int, ILocalSymbol> pins)
    {
        int slot = 0;
        foreach (IParameterSymbol parameter in method.Parameters)
        {
            if (pins.TryGetValue(parameter.Ordinal, out var pin))
            {
                if (Next() is not IConversionOperation
                    {
                        Type: IPointerTypeSymbol, Operand: ILocalReferenceOperation address
                    } || !SymbolEqualityComparer.Default.Equals(address.Local, pin) ||
                    Next() is not IPropertyReferenceOperation { Property.Name: "Length", Instance: { } view } ||
                    !IsParameter(view, parameter))
                {
                    return false;
                }
            }
            else if (ProductShape.Get(parameter.Type) is { } product)
            {
                for (int i = 0; i < product.Fields.Length; i++)
                {
                    var component = product.Fields[i];
                    IOperation? receiver = ToAbi(Next(), component.Type) switch
                    {
                        IPropertyReferenceOperation property when product.IsRecord &&
                            property.Property.Name == component.Name => property.Instance,
                        IFieldReferenceOperation field when !product.IsRecord &&
                            field.Field.CorrespondingTupleField?.Name == "Item" + (i + 1) => field.Instance,
                        _ => null
                    };
                    if (!IsParameter(receiver, parameter))
                    {
                        return false;
                    }
                }
            }
            else if (!IsParameter(ToAbi(Next(), parameter.Type), parameter))
            {
                return false;
            }
        }

        return slot == call.Arguments.Length;

        IOperation? Next()
        {
            if (slot >= call.Arguments.Length || call.Arguments[slot].Parameter?.Ordinal != slot)
            {
                return null;
            }

            return call.Arguments[slot++].Value;
        }

        static bool IsParameter(IOperation? argument, IParameterSymbol parameter) =>
            argument is IParameterReferenceOperation reference && reference.Parameter.Ordinal == parameter.Ordinal;
    }

    // Reject extra conversions. An apparently harmless intermediate narrowing
    // could lose high bits even when the final parameter widths agree.
    private static IOperation? ToAbi(IOperation? value, ITypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_Boolean)
        {
            return value is IConversionOperation
            {
                Type.SpecialType: SpecialType.System_Byte, OperatorMethod: null, Operand: IConditionalOperation
                {
                    WhenTrue: ILiteralOperation { ConstantValue.Value: 1 },
                    WhenFalse: ILiteralOperation { ConstantValue.Value: 0 }
                } select
            } ? select.Condition : null;
        }

        return type.TypeKind == TypeKind.Enum || type.SpecialType == SpecialType.System_Char
            ? (value as IConversionOperation)?.Operand : value;
    }

    private static IOperation? FromAbi(IOperation value, ITypeSymbol type)
    {
        value = UnwrapIdentity(value);
        if (type.SpecialType == SpecialType.System_Boolean)
        {
            return value is IBinaryOperation
            {
                OperatorKind: BinaryOperatorKind.NotEquals, OperatorMethod: null,
                LeftOperand: IConversionOperation
                {
                    Type.SpecialType: SpecialType.System_Int32, OperatorMethod: null,
                    Operand.Type.SpecialType: SpecialType.System_Byte
                } promotion,
                RightOperand: ILiteralOperation { ConstantValue.Value: 0 }
            } ? promotion.Operand : null;
        }

        return type.TypeKind == TypeKind.Enum || type.SpecialType == SpecialType.System_Char
            ? (value as IConversionOperation)?.Operand : value;
    }

    private static IOperation UnwrapIdentity(IOperation value) =>
        value is IConversionOperation { IsImplicit: true, OperatorMethod: null } conversion &&
        (conversion.Conversion.IsIdentity || conversion.Operand is IObjectCreationOperation &&
            SymbolEqualityComparer.Default.Equals(conversion.Operand.Type, conversion.Type))
            ? conversion.Operand : value;
}
