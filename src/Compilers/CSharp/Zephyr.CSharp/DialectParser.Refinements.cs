using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Zephyr.CSharp;

internal sealed partial class DialectParser
{
    // A refinement introduces a Boolean model and a type spelling in the
    // same declaring type. Discover names before lowering any uses so that
    // declarations may follow callers. No type syntax leaks into the CLR ABI.
    private sealed record Refinement(string Predicate, string Storage);

    private sealed class NamedRefinements
    {
        public bool IsDefinition { get; init; }
        public string? ResultType { get; set; }
        public List<Change> Replacements { get; } = [];
        public List<Change> Contracts { get; } = [];
    }

    private readonly Dictionary<string, Dictionary<string, Refinement>> _refinementScopes = new(StringComparer.Ordinal);
    private Dictionary<int, Refinement>? _imported;

    private static bool IsRefinement(MethodDeclarationSyntax method) =>
        method.ReturnType is IdentifierNameSyntax { Identifier.Text: "refinement" };

    private static string Scope(MethodDeclarationSyntax method)
    {
        IEnumerable<string> names = method.Ancestors().Reverse().SelectMany(node => node switch
        {
            BaseNamespaceDeclarationSyntax ns => ns.Name.DescendantTokens()
                .Where(t => t.IsKind(SyntaxKind.IdentifierToken)).Select(t => t.Text),
            TypeDeclarationSyntax type => [type.Identifier.Text],
            _ => Array.Empty<string>()
        });
        return "global::" + string.Join(".", names);
    }

    private void DiscoverRefinements(SyntaxNode root)
    {
        foreach (MethodDeclarationSyntax method in root.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(IsRefinement))
        {
            if (method.ParameterList.Parameters.FirstOrDefault()?.Type is not { } storage)
            {
                continue;
            }

            string scope = Scope(method);
            if (!_refinementScopes.TryGetValue(scope, out var declarations))
            {
                declarations = new Dictionary<string, Refinement>(StringComparer.Ordinal);
                _refinementScopes.Add(scope, declarations);
            }

            // Use the tokens selected by the lexer. Do not duplicate comments,
            // line breaks or conditional directives into another declaration.
            string type = string.Join(" ", storage.DescendantTokens().Select(t => t.Text));
            declarations.TryAdd(method.Identifier.ValueText, new Refinement(scope + "." + method.Identifier.Text, type));
        }
    }

    private NamedRefinements? BindRefinements(MethodDeclarationSyntax method)
    {
        if (IsRefinement(method))
        {
            var definition = new NamedRefinements { IsDefinition = true, ResultType = "bool" };
            definition.Replacements.Add(new Change(method.ReturnType.SpanStart, method.ReturnType.Span.Length, "bool"));
            return definition;
        }

        _refinementScopes.TryGetValue(Scope(method), out var declarations);
        if (declarations == null && _imported == null)
        {
            return null;
        }

        var uses = new NamedRefinements();
        int start = method.ParameterList.CloseParenToken.Span.End;
        foreach (ParameterSyntax parameter in method.ParameterList.Parameters)
        {
            if (parameter.Type is { } type && TryBind(type, out Refinement? refinement, out string bounds))
            {
                string name = parameter.Identifier.Text;
                string predicate = $"{refinement.Predicate}({name}{bounds})";
                uses.Contracts.Add(new Change(start, 0, $"global::Zephyr.Contract.RequiresRefinement({name}, {predicate}); ",
                    type.Span, Describe(type, name, bounds)));
            }
        }

        if (TryBind(method.ReturnType, out Refinement? result, out string arguments))
        {
            uses.ResultType = result.Storage;
            string predicate = $"{result.Predicate}(global::Zephyr.Contract.Result<{result.Storage}>(){arguments})";
            uses.Contracts.Add(new Change(start, 0, $"global::Zephyr.Contract.Ensures({predicate}); ",
                method.ReturnType.Span, Describe(method.ReturnType, "result", arguments)));
        }

        foreach (LocalDeclarationStatementSyntax local in method.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
        {
            TypeSyntax type = local.Declaration.Type;
            if (local.Declaration.Variables.Count > 0 && TryBind(type, out Refinement? refinement, out string bounds))
            {
                string name = local.Declaration.Variables[0].Identifier.Text;
                string predicate = $"{refinement.Predicate}({name}{bounds})";
                uses.Replacements.Add(new Change(local.SemicolonToken.Span.End, 0,
                    $" global::Zephyr.Contract.Refine({name}, {predicate});", type.Span, Describe(type, name, bounds)));
            }
        }

        return uses.Replacements.Count == 0 ? null : uses;

        // Restrict type arguments to names, including a descriptor such as
        // input.Length. Roslyn then binds the argument expressions, checks
        // their arity and types, and reports a use outside its lexical scope.
        bool TryBind(TypeSyntax type, out Refinement refinement, out string bounds)
        {
            bounds = "";
            SimpleNameSyntax? simple = NameOf(type);
            Refinement? declared = null;
            if (simple != null && type is SimpleNameSyntax)
            {
                declarations?.TryGetValue(simple.Identifier.ValueText, out declared);
            }

            declared ??= _imported?.GetValueOrDefault(type.SpanStart);
            if (simple == null || declared == null)
            {
                refinement = null!;
                return false;
            }

            if (simple is GenericNameSyntax generic)
            {
                foreach (TypeSyntax argument in generic.TypeArgumentList.Arguments)
                {
                    if (argument is not (IdentifierNameSyntax or QualifiedNameSyntax))
                    {
                        refinement = null!;
                        return false;
                    }

                    bounds += ", " + string.Concat(argument.DescendantTokens().Select(t => t.Text));
                }
            }

            refinement = declared;
            uses.Replacements.Add(new Change(type.SpanStart, type.Span.Length, declared.Storage));
            return true;
        }

        static string Describe(TypeSyntax type, string value, string bounds) =>
            $"{NameOf(type)!.Identifier.Text}({value}{bounds})";
    }

    private static SimpleNameSyntax? NameOf(TypeSyntax type) =>
        type is QualifiedNameSyntax qualified ? qualified.Right : type as SimpleNameSyntax;
}
