using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Zephyr.Native;

namespace Zephyr.Verification;

internal sealed partial class BindingValidator
{
    // Processing the outer blocks separately keeps platform and storage
    // requirements distinct from the kernel's mathematical precondition.
    private ImmutableArray<IOperation> ReadBody(MethodContract method, IMethodSymbol wrapper, IMethodSymbol import,
        BlockSyntax body)
    {
        SyntaxList<StatementSyntax> statements = body.Statements;
        int position = 0;
        string platform = _target == NativeTarget.MacOSArm64 ? "IsMacOS" : "IsLinux";
        string architecture = _target == NativeTarget.LinuxX64 ? "X64" : "Arm64";
        RequireCheck($"!global::System.OperatingSystem.{platform}() || RuntimeInformation.ProcessArchitecture != Architecture.{architecture}",
            "PlatformNotSupportedException");

        foreach (IParameterSymbol parameter in wrapper.Parameters)
        {
            if (IsSpan(parameter.Type))
            {
                RequireCheck($"{parameter.Name}.Length < 0");
            }
        }

        var pins = new Dictionary<int, ILocalSymbol>();
        foreach (IParameterSymbol parameter in wrapper.Parameters)
        {
            if (!IsSpan(parameter.Type))
            {
                continue;
            }

            var element = ((INamedTypeSymbol)parameter.Type).TypeArguments[0];
            if (position != statements.Count - 1 ||
                statements[position] is not FixedStatementSyntax
                {
                    Declaration.Variables: [var variable], Statement: BlockSyntax nested
                } || variable.Initializer?.Value is not IdentifierNameSyntax input ||
                !SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(input, _cancellation).Symbol, parameter) ||
                _model.GetDeclaredSymbol(variable, _cancellation) is not ILocalSymbol { Type: IPointerTypeSymbol pointer } pin ||
                !SymbolEqualityComparer.Default.Equals(pointer.PointedAtType, element))
            {
                throw Invalid(method, $"Expected a fixed block pinning '{parameter.Name}' through the call.");
            }

            pins.Add(parameter.Ordinal, pin);
            statements = nested.Statements;
            position = 0;
            uint size = Word.From(element)!.Value.Width / 8;
            string alignment = size == 1 ? "" : $" || (ulong){pin.Name} % {size} != 0";
            RequireCheck($"{parameter.Name}.Length != 0 && ({pin.Name} == null || (ulong){pin.Name} >> 56 != 0{alignment})");
        }

        var rejections = ImmutableArray.CreateBuilder<IOperation>();
        while (position < statements.Count && statements[position] is IfStatementSyntax)
        {
            ExpressionSyntax condition = Reject("ArgumentException");
            if (_model.GetOperation(condition, _cancellation) is not { Type.SpecialType: SpecialType.System_Boolean } guard)
            {
                throw Invalid(method, "Expected a Boolean precondition.");
            }

            rejections.Add(guard);
        }

        CheckCall(method, import, pins, statements, position);
        return rejections.ToImmutable();

        void RequireCheck(string expected, string exception = "ArgumentException")
        {
            if (!Reject(exception).IsEquivalentTo(SyntaxFactory.ParseExpression(expected)))
            {
                throw Invalid(method, "The platform, pinning or alignment check differs from the supported ABI.");
            }
        }

        ExpressionSyntax Reject(string exception)
        {
            if (position >= statements.Count || statements[position++] is not IfStatementSyntax
                {
                    Else: null, Statement: BlockSyntax
                    {
                        Statements: [ThrowStatementSyntax
                        {
                            Expression: ObjectCreationExpressionSyntax
                            {
                                ArgumentList.Arguments: [var message], Initializer: null
                            } creation
                        }]
                    }
                } check || !message.Expression.IsKind(SyntaxKind.StringLiteralExpression) ||
                _model.GetTypeInfo(creation, _cancellation).Type?.ToDisplayString() != "System." + exception)
            {
                throw Invalid(method, $"Expected a guard throwing {exception} with a literal message.");
            }

            return check.Condition;
        }
    }
}
