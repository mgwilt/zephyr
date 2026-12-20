using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.LanguageServer;

internal static class EditorFeatures
{
    private static readonly Dictionary<string, string> s_keywords = new(StringComparer.Ordinal)
    {
        ["verified"] = "Check this static method and every verified call it makes.",
        ["model"] = "Define a pure, total expression for reuse in specifications and executable code.",
        ["lemma"] = "Prove a reusable fact in a private static void method. Calls and their arguments disappear from executable code.",
        ["prove"] = "Require this call to resolve to a verified lemma. Check its preconditions and use its guarantees on this path.",
        ["requires"] = "A condition the caller must prove before entering the method.",
        ["ensures"] = "A guarantee on normal return. Use ensures on throw (Type) for a declared exceptional exit.",
        ["depends"] = "Use depends on expression to require equal results for any two valid inputs with the same observation. Requires Total and Pure.",
        ["throws"] = "Declare a framework exception and its exact condition with throws Type when condition.",
        ["exclusive"] = "Permit writes to this buffer and require separation from every other buffer argument.",
        ["move"] = "Transfer a buffer into a new local. The old binding cannot be used until reassigned.",
        ["borrow"] = "Bind a scoped writer (Span) or shared reader (ReadOnlySpan) to a region of storage.",
        ["modifies"] = "Permit writes to an entry buffer or a slice of that buffer.",
        ["borrows"] = "Return this precise view of caller storage. Writes still require a caller permission.",
        ["invariant"] = "A loop-head property proved initially and after each iteration.",
        ["decreases"] = "A nonnegative integer that strictly decreases on each back edge or recursive call.",
        ["assert"] = "Prove a fact at this program point before using it.",
        ["refined"] = "Attach a predicate to a runtime local. Prove it on initialization and after changes to any referenced value.",
        ["refinement"] = "Define a reusable value predicate. Use its name as a parameter, result or local type, with bounds such as Within<limit>.",
        ["where"] = "This predicate must hold throughout the refined local's scope, including across loop iterations.",
        ["ghost"] = "Name a proof-only value or a snapshot of initialized storage. Ghost statements disappear from the compiled method.",
        ["result"] = "The normal return value, available in postconditions.",
        ["iteration"] = "iteration() gives the completed iteration count in the innermost foreach loop.",
        ["forall"] = "Require every element or every index in a half-open interval to satisfy a predicate. Empty intervals pass.",
        ["exists"] = "Require at least one matching element or index. An empty interval has no witness.",
        ["old"] = "The value of an expression in the method entry state."
    };

    public static Task PublishAsync(Protocol protocol, OpenDocument document,
        ImmutableArray<VerificationDiagnostic> errors, CancellationToken token, Action? onFrameStarted = null)
    {
        object Diagnostic(VerificationDiagnostic error)
        {
            string message = error.Message;
            if (error.ContractChange is { } change)
            {
                message += $"\n{error.Method}";
                if (change.ReviewedSignature != change.CandidateSignature)
                {
                    message += $"\nReviewed  {change.ReviewedSignature ?? "(missing)"}\nCurrent  {change.CandidateSignature ?? "(missing)"}";
                }

                foreach (string removed in change.Removed)
                {
                    message += "\n− " + Clause(removed);
                }

                foreach (string added in change.Added)
                {
                    message += "\n+ " + Clause(added);
                }
            }

            if (error.Counterexample is { Count: > 0 } witness)
            {
                message += "\nWitness  " + string.Join(", ", witness.Select(entry => $"{entry.Key} = {entry.Value}"));
            }

            if (error.Hint != null)
            {
                message += "\n" + error.Hint;
            }

            object[] related = error.Related is { Line: > 0 } other ?
                [new { location = new { uri = other.Path, range = Range(other) }, message = "Related contract or declaration" }] : [];
            return new
            {
                range = Range(error.Location),
                severity = 1,
                code = error.Code,
                source = "Zephyr",
                message,
                relatedInformation = related,
                data = new
                {
                    method = error.Method,
                    counterexample = error.Counterexample,
                    contractChange = error.ContractChange == null ? (JsonElement?)null :
                        JsonSerializer.SerializeToElement(error.ContractChange, JsonSerializerOptions.Web)
                }
            };
        }

        return protocol.WriteAsync(new
        {
            jsonrpc = "2.0",
            method = "textDocument/publishDiagnostics",
            @params = new
            {
                uri = document.Uri,
                version = document.Version,
                diagnostics = errors.Where(e => e.Location.Line == 0 || e.Location.Path == document.Uri).Select(Diagnostic)
            }
        }, token, onFrameStarted);
    }

    public static object Symbols(OpenDocument document)
    {
        object Span(TextSpan span) => new
        {
            start = Position(document.Source.GetPosition(span.Start)),
            end = Position(document.Source.GetPosition(span.End))
        };

        return document.Source.Tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Select(declaration => new
        {
            name = declaration.Identifier.ValueText,
            detail = declaration.ReturnType + " " + declaration.ParameterList,
            kind = 6,
            range = Span(declaration.Span),
            selectionRange = Span(declaration.Identifier.Span)
        });
    }

    public static object Completions(OpenDocument document, Analysis? analysis, JsonElement position)
    {
        var items = new List<object>();
        foreach ((string keyword, string description) in s_keywords)
        {
            items.Add(new { label = keyword, kind = 14, detail = description });
        }

        if (analysis != null)
        {
            SourceDocument source = analysis.Compilation.Resolve(document.Source);
            SemanticModel model = analysis.Compilation.Compilation.GetSemanticModel(source.Tree);
            int offset = source.GetGeneratedOffset(document.Offset(position));
            foreach (ISymbol symbol in model.LookupSymbols(offset).Where(s =>
                s.Kind is SymbolKind.Local or SymbolKind.Parameter or SymbolKind.Method && s.Locations.Any(l => l.IsInSource)))
            {
                items.Add(new { label = symbol.Name, kind = symbol is IMethodSymbol ? 2 : 6, detail = symbol.ToDisplayString() });
            }
        }

        return items;
    }

    public static object? AtPosition(OpenDocument document, Analysis? analysis, JsonElement position, bool definition)
    {
        int original = document.Offset(position);
        SourceText text = document.Source.Text;
        int first = original;
        int end = original;
        while (first > 0 && IsIdentifier(text[first - 1]))
        {
            first--;
        }

        while (end < text.Length && IsIdentifier(text[end]))
        {
            end++;
        }

        string word = text.ToString(TextSpan.FromBounds(first, end));
        if (!definition && s_keywords.TryGetValue(word, out string? description))
        {
            return Hover(description);
        }

        if (analysis == null || first == end)
        {
            return null;
        }

        SourceDocument source = analysis.Compilation.Resolve(document.Source);
        SyntaxTree tree = source.Tree;
        int generated = source.GetGeneratedOffset(first);
        SyntaxNode? node = tree.GetRoot().FindToken(generated).Parent;
        if (node == null)
        {
            return null;
        }

        SemanticModel model = analysis.Compilation.Compilation.GetSemanticModel(tree);
        ISymbol? symbol = null;
        if (source.GetRefinementExpansion(first) is { } expansion)
        {
            // The original type token lowers to the storage type. Resolve
            // the name or bound in its corresponding predicate instead.
            symbol = tree.GetRoot().DescendantNodes(expansion).OfType<IdentifierNameSyntax>()
                .Where(identifier => expansion.Contains(identifier.Span) && identifier.Identifier.ValueText == word)
                .Select(identifier => model.GetSymbolInfo(identifier).Symbol)
                .FirstOrDefault(candidate => candidate is IMethodSymbol or ILocalSymbol or IParameterSymbol or IFieldSymbol);
        }

        symbol ??= model.GetDeclaredSymbol(node) ?? model.GetSymbolInfo(node).Symbol;
        if (symbol == null)
        {
            return null;
        }

        if (definition)
        {
            return symbol.Locations.Where(l => l.IsInSource).Select(analysis.Compilation.Map)
                .Where(l => l.Line > 0).Select(l => new { uri = l.Path, range = Range(l) }).ToArray();
        }

        string detail = symbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        if (symbol is IMethodSymbol method && analysis.Result.Methods.FirstOrDefault(m =>
            m.Method == method.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)) is { } verified)
        {
            bool mismatch = analysis.Result.Diagnostics.Any(d => d.Code == "ZPH3001");
            string status = mismatch ? "Review failed" : !verified.Verified ? "Failed" :
                analysis.Result.Success ? "Verified" : "Local proof passed · group failed";
            string target = verified.IsLemma ? "Lemma · calls erased" : analysis.Group.CheckIl ? "C# + CIL" : "C#";
            string pin = analysis.Group.Review is { } review ? $"\nPinned review {review.Hash[..12]}" : "";
            detail = verified.Signature + $"\n{status} · {target} · {verified.Obligations.Length} obligations" +
                (verified.Reused ? " · reused" : "") + pin + "\n" +
                string.Join("\n", verified.Contracts.Where(c => c != "Verified").Select(Clause));
        }

        return Hover(detail);

        static bool IsIdentifier(char ch) => ch == '_' || char.IsLetterOrDigit(ch);
        static object Hover(string value) => new { contents = new { kind = "plaintext", value } };
    }

    private static string Clause(string text) => text.Replace("global::Zephyr.Contract.", "", StringComparison.Ordinal);

    private static object Position(LinePosition position) => new { line = position.Line, character = position.Character };

    private static object Range(SourceLocation location) => new
    {
        start = new { line = Math.Max(0, location.Line - 1), character = Math.Max(0, location.Column - 1) },
        end = new { line = Math.Max(0, location.EndLine - 1), character = Math.Max(0, location.EndColumn - 1) }
    };
}
