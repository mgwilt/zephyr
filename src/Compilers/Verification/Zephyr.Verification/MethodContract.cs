using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Zephyr.CSharp;

namespace Zephyr.Verification;

internal sealed record Clause(string Kind, IOperation Expression, IInvocationOperation Call)
{
    public Location Location => Expression.Syntax.GetLocation();
    public string Text => Expression.Syntax.ToString();
}

internal sealed class MethodContract
{
    private readonly HashSet<string> _attributes;
    private readonly string _localHash;

    public IMethodSymbol Symbol { get; }
    public MethodDeclarationSyntax Declaration { get; }
    public SemanticModel Model { get; }
    public ImmutableArray<Clause> Clauses { get; }
    public Clause? DependsOn { get; }
    public ImmutableArray<IParameterSymbol> ExclusiveParameters { get; }
    public bool HasWrites => !ExclusiveParameters.IsEmpty || OfKind("Modifies").Any();
    public ImmutableArray<string> PublicContract { get; }
    public ImmutableArray<INamedTypeSymbol> ContractEnums { get; }
    public ImmutableArray<INamedTypeSymbol> ContractRecords { get; }
    public ImmutableArray<INamedTypeSymbol> UsedRecords { get; }
    public string Name { get; }
    public string Signature { get; }
    public string Hash { get; private set; }
    public IOperation? Definition { get; }
    public ImmutableArray<MethodContract> Models { get; private set; } = [];
    public Location Location => Declaration.Identifier.GetLocation();
    public bool IsModel => _attributes.Contains("ModelAttribute");
    public bool IsRefinement => _attributes.Contains("RefinementAttribute");
    public bool IsLemma => _attributes.Contains("LemmaAttribute");
    public bool Total => IsModel || IsLemma || _attributes.Contains("TotalAttribute");
    public bool NoAlloc => IsModel || IsLemma || _attributes.Contains("NoAllocAttribute");
    public bool NoThrow => Total || _attributes.Contains("NoThrowAttribute");
    public bool Pure => IsModel || IsLemma || _attributes.Contains("PureAttribute");
    public bool CheckedEntryPoint => _attributes.Contains("CheckedEntryPointAttribute");
    public IEnumerable<Clause> OfKind(string kind) => Clauses.Where(c => c.Kind == kind);

    public MethodContract(IMethodSymbol symbol, MethodDeclarationSyntax declaration, SemanticModel model, string? scope = null)
    {
        Symbol = symbol;
        Name = (scope == null ? "" : $"[{scope}]") + symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        Declaration = declaration;
        Model = model;
        _attributes = GetAttributes(symbol).ToHashSet(StringComparer.Ordinal);
        ExclusiveParameters = symbol.Parameters.Where(IsExclusive).ToImmutableArray();
        var clauses = ImmutableArray.CreateBuilder<Clause>();
        if (declaration.Body is { } body)
        {
            foreach (StatementSyntax statement in body.Statements)
            {
                if (model.GetOperation(statement) is not IExpressionStatementOperation { Operation: IInvocationOperation call } ||
                    !IsMarker(call.TargetMethod) ||
                    call.TargetMethod.Name is not ("Requires" or "RequiresRefinement" or "Ensures" or "Modifies" or "Borrows" or
                        "ThrowsWhen" or "EnsuresOnThrow" or "Decreases" or "DependsOn"))
                {
                    break;
                }

                string kind = call.TargetMethod.Name == "RequiresRefinement" ? "Requires" : call.TargetMethod.Name;
                clauses.Add(new Clause(kind, call.Arguments[^1].Value, call));
            }
        }

        Clauses = clauses.ToImmutable();
        DependsOn = Clauses.FirstOrDefault(c => c.Kind == "DependsOn");
        if (IsModel && model.GetOperation(declaration) is IMethodBodyOperation method &&
            (method.BlockBody ?? method.ExpressionBody) is { } block &&
            block.Operations.Length == Clauses.Length + 1 &&
            block.Operations[^1] is IReturnOperation { ReturnedValue: { } value })
        {
            Definition = value;
        }

        Signature = symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat
            .WithMemberOptions(SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeType |
                               SymbolDisplayMemberOptions.IncludeAccessibility | SymbolDisplayMemberOptions.IncludeModifiers |
                               SymbolDisplayMemberOptions.IncludeParameters)
            .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName |
                                  SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeDefaultValue));
        ContractRecords = FindRecords(symbol, SpecificationTerms());
        UsedRecords = FindRecords(symbol, model.GetOperation(declaration)?.DescendantsAndSelf() ?? []);
        ContractEnums = GetContractEnums(symbol, SpecificationTerms(), ContractRecords);
        PublicContract = _attributes.Order(StringComparer.Ordinal).Select(a => a[..^"Attribute".Length])
            .Concat(ExclusiveParameters.Select(p => $"Exclusive({p.Name})"))
            .Concat(ContractEnums.Select(EnumDefinition))
            .Concat(ContractRecords.Select(ProductShape.Definition))
            .Concat(Clauses.Select(c => c.Call.Syntax.WithoutTrivia().NormalizeWhitespace(eol: "\n").ToString()))
            .Concat(Definition == null ? [] : new[] { "model => " + Definition.Syntax.WithoutTrivia().NormalizeWhitespace(eol: "\n") })
            .ToImmutableArray();
        // Lock the meaning of the contract as well as the spelling. For example, a
        // constant can change without an edit to the Requires expression that uses it.
        Hash = _localHash = HashText(Signature + "\n" + string.Join("\n", PublicContract) + "\n" +
            string.Join("\n", SpecificationTerms().Select(SemanticIdentity)));
    }

    private IEnumerable<IOperation> SpecificationTerms()
    {
        IEnumerable<IOperation> terms = Clauses.SelectMany(c => c.Call.DescendantsAndSelf());
        return Definition == null ? terms : terms.Concat(Definition.DescendantsAndSelf());
    }

    // A changed model changes every specification that expands it. Hash the
    // reachable definitions in stable order, without recursing on the host stack.
    public void BindModels(IReadOnlyDictionary<IMethodSymbol, MethodContract> contracts)
    {
        var seen = new HashSet<MethodContract> { this };
        var work = new Stack<MethodContract>();
        work.Push(this);
        while (work.TryPop(out MethodContract? current))
        {
            foreach (IInvocationOperation call in current.SpecificationTerms().OfType<IInvocationOperation>())
            {
                if (contracts.TryGetValue(call.TargetMethod, out MethodContract? model) && model.IsModel && seen.Add(model))
                {
                    work.Push(model);
                }
            }
        }

        seen.Remove(this);
        if (seen.Count != 0)
        {
            Models = seen.OrderBy(m => m.Name, StringComparer.Ordinal).ToImmutableArray();
            Hash = HashText(_localHash + string.Concat(Models.Select(m => m._localHash)));
        }
    }

    // Named enums hide their width and constants in the display signature, even
    // though both are part of the reviewed interface. Include nested buffer
    // element types and constants used only by a specification.
    internal static string EnumDefinition(INamedTypeSymbol type)
    {
        IEnumerable<string> members = type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue)
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .Select(f => f.Name + " = " + Convert.ToString(f.ConstantValue, CultureInfo.InvariantCulture));
        return $"enum {type.ToDisplayString()} : {type.EnumUnderlyingType!.ToDisplayString()} {{ {string.Join(", ", members)} }}";
    }

    private static ImmutableArray<INamedTypeSymbol> FindRecords(IMethodSymbol method, IEnumerable<IOperation> terms)
    {
        var records = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        Add(method.ReturnType);
        foreach (IParameterSymbol parameter in method.Parameters)
        {
            Add(parameter.Type);
        }

        foreach (IOperation operation in terms)
        {
            Add(operation.Type);
        }

        return [.. records.OrderBy(t => t.ToDisplayString(), StringComparer.Ordinal)];

        void Add(ITypeSymbol? type)
        {
            if (type is INamedTypeSymbol named && ProductShape.Get(named) is { IsRecord: true })
            {
                records.Add(named);
            }
        }
    }

    private static ImmutableArray<INamedTypeSymbol> GetContractEnums(IMethodSymbol method, IEnumerable<IOperation> terms,
        ImmutableArray<INamedTypeSymbol> records)
    {
        var enums = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (INamedTypeSymbol record in records)
        {
            foreach (ProductShape.Component field in ProductShape.Get(record)!.Fields)
            {
                Add(field.Type);
            }
        }

        Add(method.ReturnType);
        foreach (IParameterSymbol parameter in method.Parameters)
        {
            Add(parameter.Type);
        }

        foreach (IOperation operation in terms)
        {
            Add(operation.Type);
        }

        return [.. enums.OrderBy(t => t.ToDisplayString(), StringComparer.Ordinal)];

        void Add(ITypeSymbol? type)
        {
            switch (type)
            {
                case INamedTypeSymbol { EnumUnderlyingType: not null } enumeration:
                    enums.Add(enumeration);
                    break;
                case IArrayTypeSymbol array:
                    Add(array.ElementType);
                    break;
                case INamedTypeSymbol { IsGenericType: true } generic:
                    foreach (ITypeSymbol argument in generic.TypeArguments)
                    {
                        Add(argument);
                    }
                    break;
            }
        }
    }

    internal static string SemanticIdentity(IOperation operation)
    {
        string detail = operation switch
        {
            IInvocationOperation call => call.TargetMethod.ToDisplayString(),
            IPropertyReferenceOperation property => property.Property.ToDisplayString(),
            IFieldReferenceOperation field => field.Field.ToDisplayString(),
            IBinaryOperation binary => $"{binary.OperatorKind}/{binary.IsChecked}",
            ITupleBinaryOperation binary => binary.OperatorKind.ToString(),
            IUnaryOperation unary => $"{unary.OperatorKind}/{unary.IsChecked}",
            IConversionOperation conversion => $"{conversion.Conversion}/{IsCheckedConversion(conversion)}",
            IParameterReferenceOperation reference => reference.Parameter.Ordinal.ToString(CultureInfo.InvariantCulture),
            _ => ""
        };
        string? literal = operation.ConstantValue.HasValue
            ? Convert.ToString(operation.ConstantValue.Value, CultureInfo.InvariantCulture) ?? "null" : "";
        return $"{operation.Kind}|{operation.Type?.ToDisplayString()}|{detail}|{literal}";
    }

    public static string HashText(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // Roslyn can leave IsChecked false for an explicit enum conversion or
    // an explicit tuple cast with implicit component operations. Both obey
    // the overflow context of the defining compilation, including in models
    // imported into a compilation with a different default.
    public static bool IsCheckedConversion(IConversionOperation conversion)
    {
        Conversion kind = conversion.GetConversion();
        if (conversion.IsChecked || conversion.ConstantValue.HasValue ||
            !kind.IsEnumeration && (conversion.IsImplicit || !kind.IsTupleConversion))
        {
            return conversion.IsChecked;
        }

        foreach (SyntaxNode node in conversion.Syntax.AncestorsAndSelf())
        {
            if (node is CheckedExpressionSyntax expression)
            {
                return expression.Keyword.IsKind(SyntaxKind.CheckedKeyword);
            }

            if (node is CheckedStatementSyntax statement)
            {
                return statement.Keyword.IsKind(SyntaxKind.CheckedKeyword);
            }
        }

        return conversion.SemanticModel!.Compilation.Options.CheckOverflow;
    }

    public static bool IsMarker(IMethodSymbol method) =>
        IsContractType(method.ContainingType) && method.ContainingType.Name == "Contract";

    public static bool IsContractType(INamedTypeSymbol? type) =>
        type is { ContainingAssembly.Name: "Zephyr.Contracts", ContainingType: null } &&
        type.ContainingNamespace.ToDisplayString() == "Zephyr" && type.Locations.Any(l => l.IsInMetadata);

    public static bool IsFrameworkType(ITypeSymbol? type) =>
        type?.ContainingAssembly?.Name is "System.Private.CoreLib" or "System.Runtime" or "System.Memory" &&
        type.Locations.Any(l => l.IsInMetadata);

    // An eighth field would require a nested Rest tuple. Restrict both
    // verification layers to flat framework tuples of primitive values.
    public static bool IsPrimitiveTuple(ITypeSymbol? type) =>
        type is INamedTypeSymbol { IsTupleType: true, TupleElements.Length: >= 2 and <= 7 } tuple &&
        IsFrameworkType((tuple.TupleUnderlyingType ?? tuple).OriginalDefinition) &&
        tuple.TupleElements.All(field => field.Type.SpecialType == SpecialType.System_Boolean || Word.From(field.Type) != null);

    public static bool IsExclusive(IParameterSymbol parameter) => parameter.GetAttributes().Any(attribute =>
        IsContractType(attribute.AttributeClass) && attribute.AttributeClass!.Name == "ExclusiveAttribute");

    public static IEnumerable<string> GetAttributes(IMethodSymbol symbol) =>
        symbol.GetAttributes().Select(x => x.AttributeClass)
            .Where(IsContractType)
            .Select(type => type!.Name);

    public MethodVerification Report(ZephyrCompilation compilation, IEnumerable<ProofObligation> obligations,
        IEnumerable<string> dependencies, bool success) =>
        new(Name, Signature, compilation.Map(Location), Hash, PublicContract,
            dependencies.Order(StringComparer.Ordinal).ToImmutableArray(), obligations.ToImmutableArray(), success);
}
