using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Zephyr.Analyzers;

/// <summary>Cheap, local feedback in the editor. The build verification step is authoritative.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ContractAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor s_missing = new(
        "ZPH0001", "Missing verification boundary", "'{0}' requires a method marked [Verified]",
        "Zephyr", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_signature = new(
        "ZPH0002", "Unsupported method shape", "Verified method '{0}' must be static, synchronous, non-generic and have a body",
        "Zephyr", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_position = new(
        "ZPH0003", "Misplaced specification", "Place '{0}' before executable statements in the method or loop body",
        "Zephyr", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_unallocated = new(
        "ZPH0004", "Allocation in a NoAlloc method", "Allocation is forbidden by [NoAlloc]",
        "Zephyr", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor s_refinement = new(
        "ZPH0006", "Misplaced local refinement", "Place 'Refine' immediately after the declaration of its initialized local",
        "Zephyr", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [s_missing, s_signature, s_position, s_unallocated, s_refinement];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            if (start.Compilation.GetTypeByMetadataName("Zephyr.VerifiedAttribute") is not { } verified ||
                start.Compilation.GetTypeByMetadataName("Zephyr.Contract") is not { } contract)
            {
                return;
            }

            start.RegisterSyntaxNodeAction(c => AnalyzeMethod(c, verified), SyntaxKind.MethodDeclaration);
            start.RegisterOperationAction(c => AnalyzeInvocation(c, contract, verified), OperationKind.Invocation);
            start.RegisterOperationAction(AnalyzeAllocation, OperationKind.ArrayCreation, OperationKind.ObjectCreation,
                OperationKind.CollectionExpression, OperationKind.ArrayElementReference, OperationKind.SlicePattern);
        });
    }

    private static bool IsVerified(IMethodSymbol symbol, INamedTypeSymbol verified) =>
        symbol.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, verified));

    private static void AnalyzeMethod(SyntaxNodeAnalysisContext context, INamedTypeSymbol verified)
    {
        var syntax = (MethodDeclarationSyntax)context.Node;
        if (context.SemanticModel.GetDeclaredSymbol(syntax, context.CancellationToken) is not { } symbol)
        {
            return;
        }

        if (IsVerified(symbol, verified))
        {
            if (!symbol.IsStatic || symbol.IsAsync || symbol.IsGenericMethod || syntax.Body == null && syntax.ExpressionBody == null)
            {
                context.ReportDiagnostic(Diagnostic.Create(s_signature, syntax.Identifier.GetLocation(), symbol.Name));
            }
        }
        else if (symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ContainingAssembly.Name == "Zephyr.Contracts") is { } attribute)
        {
            context.ReportDiagnostic(Diagnostic.Create(s_missing, syntax.Identifier.GetLocation(), attribute.AttributeClass!.Name));
        }
        else if (symbol.Parameters.Any(p => p.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "Zephyr.ExclusiveAttribute")))
        {
            context.ReportDiagnostic(Diagnostic.Create(s_missing, syntax.Identifier.GetLocation(), "Exclusive"));
        }
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, INamedTypeSymbol contract, INamedTypeSymbol verified)
    {
        var call = (IInvocationOperation)context.Operation;
        if (call.TargetMethod is { Name: "ToArray", ContainingType: { } type, ReturnType: IArrayTypeSymbol } &&
            type.Locations.Any(l => l.IsInMetadata) && type.OriginalDefinition.ToDisplayString() is
                "System.Span<T>" or "System.ReadOnlySpan<T>" or "System.Linq.Enumerable")
        {
            AnalyzeAllocation(context);
            return;
        }

        bool marker = SymbolEqualityComparer.Default.Equals(call.TargetMethod.ContainingType, contract);
        if (!marker && !call.TargetMethod.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "Zephyr.LemmaAttribute"))
        {
            return;
        }

        string name = call.TargetMethod.Name;
        if (context.ContainingSymbol is not IMethodSymbol owner || !IsVerified(owner, verified))
        {
            context.ReportDiagnostic(Diagnostic.Create(s_missing, call.Syntax.GetLocation(), name));
            return;
        }

        if (marker && name == "Refine")
        {
            if (!FollowsDeclaration(call))
            {
                context.ReportDiagnostic(Diagnostic.Create(s_refinement, call.Syntax.GetLocation()));
            }

            return;
        }

        if (!marker || name is not ("Requires" or "RequiresRefinement" or "Ensures" or "ThrowsWhen" or "EnsuresOnThrow" or
            "Modifies" or "Borrows" or "DependsOn" or "Invariant" or "Decreases"))
        {
            return;
        }

        if (call.Parent is not IExpressionStatementOperation { Parent: IBlockOperation block } statement ||
            (name == "Invariant" && block.Parent is not ILoopOperation) ||
            (name != "Decreases" && name != "Invariant" && block.Parent is not IMethodBodyOperation) ||
            block.Operations.TakeWhile(item => item != statement).Any(previous =>
                previous is not IExpressionStatementOperation { Operation: IInvocationOperation marker } ||
                !SymbolEqualityComparer.Default.Equals(marker.TargetMethod.ContainingType, contract) ||
                marker.TargetMethod.Name is "Assert" or "Ghost" or "Move" or "Borrow" or "Refine"))
        {
            context.ReportDiagnostic(Diagnostic.Create(s_position, call.Syntax.GetLocation(), name));
        }
    }

    private static bool FollowsDeclaration(IInvocationOperation call)
    {
        if (call.Parent is IExpressionStatementOperation { Parent: IBlockOperation block } statement &&
            call.Arguments.Length == 2 && call.Arguments[0] is { Parameter.Ordinal: 0, Value: ILocalReferenceOperation local })
        {
            int index = block.Operations.IndexOf(statement);
            return index > 0 && block.Operations[index - 1] is IVariableDeclarationGroupOperation { Declarations.Length: 1 } group &&
                group.Declarations[0] is { Declarators.Length: 1 } declaration &&
                declaration.Declarators[0] is { Initializer: not null } variable &&
                SymbolEqualityComparer.Default.Equals(variable.Symbol, local.Local);
        }

        return false;
    }

    private static void AnalyzeAllocation(OperationAnalysisContext context)
    {
        bool allocates = context.Operation switch
        {
            ICollectionExpressionOperation collection when collection.Type?.OriginalDefinition.ToDisplayString() is
                "System.Span<T>" or "System.ReadOnlySpan<T>" =>
                collection.Elements.Any(item => item is ISpreadOperation),
            ISlicePatternOperation slice => slice.InputType is IArrayTypeSymbol &&
                slice.Pattern is not (null or IDiscardPatternOperation),
            IArrayElementReferenceOperation element => element.Type is IArrayTypeSymbol &&
                element.Indices.Length == 1 && element.Indices[0].Type?.ToDisplayString() == "System.Range",
            _ => context.Operation.Type?.IsReferenceType == true
        };
        // Attribute constructors and their array arguments are metadata.
        // Roslyn also exposes these operations on the annotated method.
        if (allocates && !context.Operation.Syntax.AncestorsAndSelf().Any(node => node is AttributeSyntax) &&
            context.ContainingSymbol.GetAttributes().Any(a =>
                a.AttributeClass?.ToDisplayString() is "Zephyr.NoAllocAttribute" or "Zephyr.LemmaAttribute"))
        {
            context.ReportDiagnostic(Diagnostic.Create(s_unallocated, context.Operation.Syntax.GetLocation()));
        }
    }
}
