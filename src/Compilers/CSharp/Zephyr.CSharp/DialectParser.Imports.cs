using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Zephyr.CSharp;

internal sealed partial class DialectParser
{
    // Resolve a project-level rule only where ordinary C# could not bind a
    // type. This preserves real types and aliases named like an imported rule.
    // Roslyn supplies accessibility, namespace, partial type and using scope.
    public static SourceDocument BindImports(SourceDocument source, CSharpCompilation declarations)
    {
        if (!source.IsDialect)
        {
            return source;
        }

        SemanticModel? model = null;
        Dictionary<int, Refinement>? imports = null;
        foreach (var method in source.Tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            Resolve(method.ReturnType);
            foreach (ParameterSyntax parameter in method.ParameterList.Parameters)
            {
                if (parameter.Type != null)
                {
                    Resolve(parameter.Type);
                }
            }

            foreach (var local in method.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
            {
                Resolve(local.Declaration.Type);
            }
        }

        if (imports == null)
        {
            return source;
        }

        var options = (CSharpParseOptions)source.Tree.Options;
        var parser = new DialectParser(source.Text.ToString(), options) { _imported = imports };
        parser.Scan(options);
        parser.ExpandMethods(options);
        return parser.Finish(source.Path, options, source);

        void Resolve(TypeSyntax syntax)
        {
            if (NameOf(syntax) is not { } name || syntax.IsVar || syntax.ContainsDiagnostics)
            {
                return;
            }

            model ??= declarations.GetSemanticModel(source.Tree);
            if (model.GetTypeInfo(syntax).Type is { TypeKind: not TypeKind.Error })
            {
                return;
            }

            INamedTypeSymbol? container = null;
            if (syntax is QualifiedNameSyntax qualified)
            {
                container = model.GetSymbolInfo(qualified.Left).Symbol as INamedTypeSymbol;
                if (container == null)
                {
                    return;
                }
            }

            string member = name.Identifier.ValueText;
            var symbols = model.LookupSymbols(syntax.SpanStart, container, member).OfType<IMethodSymbol>()
                .Where(m => m.IsStatic && !m.IsGenericMethod && m.Parameters.Length > 0 &&
                    m.GetAttributes().Any(a => a.AttributeClass is
                    { Name: "RefinementAttribute", ContainingAssembly.Name: "Zephyr.Contracts" } type &&
                        type.ContainingNamespace.ToDisplayString() == "Zephyr")).Take(2).ToArray();
            if (symbols is not [var symbol])
            {
                // Leave an unresolved or ambiguous type for the compiler.
                return;
            }

            var format = SymbolDisplayFormat.FullyQualifiedFormat;
            string escaped = SyntaxFacts.GetKeywordKind(member) == SyntaxKind.None ? member : "@" + member;
            var refinement = new Refinement(symbol.ContainingType.ToDisplayString(format) + "." + escaped,
                symbol.Parameters[0].Type.ToDisplayString(format));
            imports ??= [];
            imports[source.GetOriginalOffset(syntax.SpanStart)] = refinement;
        }
    }
}
