using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Zephyr.CSharp;

/// <summary>
/// A contextual extension to Roslyn's grammar. Let the real lexer handle strings,
/// comments, directives and escaped names. Mask clauses without moving a character,
/// let Roslyn parse the method boundaries, then expand into bound C# markers.
/// </summary>
internal sealed partial class DialectParser
{
    private readonly string _text;
    private readonly SyntaxToken[] _tokens;
    private readonly char[] _masked;
    private readonly List<Change> _changes = [];
    private readonly List<Clause> _clauses = [];
    private readonly Dictionary<int, string> _modifiers = [];
    private readonly HashSet<int> _exclusive = [];
    private readonly Dictionary<int, string> _ownership = [];

    private readonly record struct Change(int Start, int Length, string Replacement,
        TextSpan? Origin = null, string? Description = null);
    private readonly record struct Clause(int Keyword, int End, int Anchor);

    private DialectParser(string text, CSharpParseOptions options)
    {
        _text = text;
        _tokens = SyntaxFactory.ParseTokens(text, options: options).ToArray();
        _masked = text.ToCharArray();
    }

    internal static SourceDocument Parse(string path, string text, CSharpParseOptions options)
    {
        var parser = new DialectParser(text, options);
        parser.Scan(options);
        parser.ExpandMethods(options);
        return parser.Finish(path, options);
    }

    private bool IsClause(int index) =>
        _tokens[index].Text is "requires" or "ensures" or "modifies" or "borrows" or "decreases" or "throws" ||
        _tokens[index].Text == "depends" && _tokens[index + 1].Text == "on";

    private bool IsMethodModifier(int i, string previous)
    {
        if (_tokens[i].Text is not ("verified" or "model" or "lemma") ||
            previous is not ("{" or "}" or ";" or "]" or "public" or "internal" or "private" or "protected" or
                "static" or "unsafe" or "async" or "partial" or "extern" or "new" or "readonly" or "verified" or "model" or "lemma"))
        {
            return false;
        }

        // A name like 'model' can still be a type, variable or attribute argument.
        SyntaxToken next = _tokens[i + 1];
        if (next.Text == "(")
        {
            int depth = 1;
            for (int j = i + 2; j + 2 < _tokens.Length; j++)
            {
                depth += _tokens[j].Text switch { "(" => 1, ")" => -1, _ => 0 };
                if (depth == 0)
                {
                    return _tokens[j + 1].IsKind(SyntaxKind.IdentifierToken) && _tokens[j + 2].Text == "(";
                }
            }

            return false;
        }

        return SyntaxFacts.IsPredefinedType(next.Kind()) || next.Text is "static" or "public" or "internal" or
            "private" or "protected" or "ref" or "unsafe" or "partial" ||
            next.IsKind(SyntaxKind.IdentifierToken) && i + 2 < _tokens.Length && _tokens[i + 2].Text != "(";
    }

    private static bool StartsStatementExpression(string next) =>
        next is not (";" or "=" or "+=" or "-=" or "*=" or "/=" or "%=" or "&=" or "|=" or "^=" or
            "++" or "--" or "<<" or ">>" or "<<=" or ">>=" or ">>>=" or "??=" or "." or "?" or "[" or ":");

    private void Scan(CSharpParseOptions options)
    {
        for (int i = 0; i < _tokens.Length - 1; i++)
        {
            SyntaxToken current = _tokens[i];
            string previous = i > 0 ? _tokens[i - 1].Text : "";
            if (IsMethodModifier(i, previous))
            {
                _modifiers.Add(current.SpanStart, current.Text);
                Mask(current.Span);
            }
            else if (current.Text == "exclusive" && previous is "(" or "," or "]" &&
                _tokens[i + 1].Text is not ("," or ")" or "." or "="))
            {
                _exclusive.Add(current.SpanStart);
                Mask(current.Span);
            }
            else if (current.Text is "move" or "borrow" && previous is "{" or ";" or "}" &&
                i + 2 < _tokens.Length && _tokens[i + 2].Text is not ("=" or ";" or "(") &&
                (_tokens[i + 1].IsKind(SyntaxKind.IdentifierToken) || SyntaxFacts.IsPredefinedType(_tokens[i + 1].Kind())))
            {
                _ownership.Add(current.SpanStart, current.Text);
                Mask(current.Span);
            }
            else if (previous == ")" && IsClause(i))
            {
                int anchor = _tokens[i - 1].SpanStart;
                while (i < _tokens.Length - 1 && IsClause(i))
                {
                    int end = FindEnd(i, header: true);
                    if (end == i + 1)
                    {
                        break; // Leave malformed syntax for the C# parser.
                    }

                    _clauses.Add(new Clause(i, end, anchor));
                    Mask(TextSpan.FromBounds(_tokens[i].SpanStart, _tokens[end - 1].Span.End));
                    i = end;
                }

                if (i > 0 && _tokens[i].SpanStart != current.SpanStart)
                {
                    i--;
                }
            }
            else if (current.Text == "refined" && previous is "{" or ";" or "}" &&
                TryExpandRefinement(i, options, out int following))
            {
                i = following - 1;
            }
            else if (current.Text == "ghost" && previous is "{" or ";" or "}" &&
                TryExpandGhost(i, out int after))
            {
                i = after - 1;
            }
            else if (current.Text == "prove" && previous is "{" or ";" or "}" or ")" or "else" or ":" &&
                _tokens[i + 1].IsKind(SyntaxKind.IdentifierToken) && i + 2 < _tokens.Length &&
                _tokens[i + 2].Text is "(" or "." or "::")
            {
                int end = FindEnd(i, header: false);
                if (end > i + 2 && _tokens[end - 1].Text == ";")
                {
                    // Bind the target normally. The marker forces the verifier
                    // to check the overload actually selected by Roslyn, even
                    // after a refactor. A block keeps an enclosing if intact.
                    Mask(current.Span);
                    _changes.Add(new Change(current.SpanStart, current.Span.Length, "{ global::Zephyr.Contract.Prove();"));
                    _changes.Add(new Change(_tokens[end - 1].Span.End, 0, " }"));
                    ExpandTerms(i + 2, end, returnType: null);
                    i = end - 1;
                }
            }
            else if (previous is "{" or ";" or "}" && current.Text is "assert" or "invariant" or "decreases" &&
                StartsStatementExpression(_tokens[i + 1].Text))
            {
                int end = FindEnd(i, header: false);
                if (end > i + 1 && _tokens[end - 1].Text == ";")
                {
                    // A predicate followed by a binder can look like a
                    // local function declaration to the discovery parser.
                    // Leave an empty statement at its original position.
                    Mask(TextSpan.FromBounds(current.SpanStart, _tokens[end - 1].SpanStart));
                    ExpandClause(new Clause(i, end, -1), null, false);
                    i = end - 1;
                }
            }
        }
    }

    // Keep the ordinary declaration and its exact token positions. Only
    // recognize 'where' after a complete, initialized, single local. A
    // contextual name such as @where must still bind as a C# identifier.
    private bool TryExpandRefinement(int start, CSharpParseOptions options, out int end)
    {
        end = FindEnd(start, header: false);
        if (end < start + 8 || _tokens[end - 1].Text != ";")
        {
            return false;
        }

        int where = start + 5;
        while (where < end - 2 && (_tokens[where].Text != "where" ||
            _tokens[where - 1].Kind() is not (SyntaxKind.IdentifierToken or SyntaxKind.NumericLiteralToken or
                SyntaxKind.CharacterLiteralToken or SyntaxKind.TrueKeyword or SyntaxKind.FalseKeyword or
                SyntaxKind.DefaultKeyword or SyntaxKind.CloseParenToken or SyntaxKind.CloseBraceToken or SyntaxKind.CloseBracketToken)))
        {
            where++;
        }

        if (where == end - 2)
        {
            return false;
        }

        SyntaxToken keyword = _tokens[start];
        SyntaxToken separator = _tokens[where];
        SyntaxToken last = _tokens[end - 1];
        string declaration = _text[_tokens[start + 1].SpanStart..separator.SpanStart] + ";";
        if (SyntaxFactory.ParseStatement(declaration, options: options) is not LocalDeclarationStatementSyntax
            {
                ContainsDiagnostics: false, Modifiers.Count: 0,
                Declaration.Variables: [{ Initializer: not null } variable]
            })
        {
            return false;
        }

        Mask(keyword.Span);
        Mask(TextSpan.FromBounds(separator.SpanStart, last.SpanStart));
        _changes.Add(new Change(keyword.SpanStart, keyword.Span.Length, ""));
        _changes.Add(new Change(separator.SpanStart, separator.Span.Length,
            $"; global::Zephyr.Contract.Refine({variable.Identifier.Text},"));
        _changes.Add(new Change(last.SpanStart, 1, ");"));
        ExpandTerms(where + 1, end, returnType: null);
        return true;
    }

    // An out variable binds the name and its type in the surrounding C#
    // block. The outer conditional call erases both the binding and RHS.
    private bool TryExpandGhost(int start, out int end)
    {
        end = FindEnd(start, header: false);
        if (end <= start + 3 || _tokens[end - 1].Text != ";")
        {
            return false;
        }

        int assignment = Array.FindIndex(_tokens, start + 1, end - start - 2, t => t.Text == "=");
        SyntaxToken first = _tokens[start + 1];
        if (assignment < start + 2 || !_tokens[assignment - 1].IsKind(SyntaxKind.IdentifierToken) ||
            !(first.IsKind(SyntaxKind.IdentifierToken) || SyntaxFacts.IsPredefinedType(first.Kind()) || first.Text == "(") ||
            _tokens[start + 1].Text == "(" && (assignment < start + 4 || _tokens[assignment - 2].Text != ")"))
        {
            return false;
        }

        SyntaxToken keyword = _tokens[start];
        _changes.Add(new Change(keyword.SpanStart, keyword.Span.Length,
            "global::Zephyr.Contract.Ghost(global::Zephyr.Contract.Bind(out"));
        _changes.Add(new Change(_tokens[assignment].SpanStart, 1, ","));
        _changes.Add(new Change(_tokens[end - 1].SpanStart, 1, "));"));
        ExpandTerms(assignment + 1, end, returnType: null);
        return true;
    }

    private int FindEnd(int start, bool header)
    {
        int depth = 0;
        int expression = _tokens[start].Text == "depends" ? start + 2 : start + 1;
        for (int i = start + 1; i < _tokens.Length - 1; i++)
        {
            string token = _tokens[i].Text;
            if (depth == 0)
            {
                if (token == ";")
                {
                    return i + 1;
                }

                // A top-level switch expression belongs to the clause. Its braces,
                // arm arrows and any nested switches cannot delimit the method.
                if (token is "}" or "=>" || token == "{" && _tokens[i - 1].Text != "switch" ||
                    header && i > expression && IsClause(i) && _tokens[i - 1].Text != ".")
                {
                    return i;
                }
            }

            depth += token switch { "(" or "[" or "{" => 1, ")" or "]" or "}" => -1, _ => 0 };
        }

        return start + 1;
    }

    private void Mask(TextSpan span)
    {
        for (int i = span.Start; i < span.End; i++)
        {
            if (_masked[i] is not ('\r' or '\n'))
            {
                _masked[i] = ' ';
            }
        }
    }

    private void ExpandMethods(CSharpParseOptions options)
    {
        if (_imported == null && _modifiers.Count == 0 && _clauses.Count == 0 && _exclusive.Count == 0 && _ownership.Count == 0 &&
            !_tokens.Any(t => t.Text == "refinement"))
        {
            return;
        }

        SyntaxNode root = CSharpSyntaxTree.ParseText(new string(_masked), options).GetRoot();
        if (_ownership.Count != 0)
        {
            ExpandOwnership(root);
        }

        DiscoverRefinements(root);
        foreach (MethodDeclarationSyntax method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            int previous = method.GetFirstToken().GetPreviousToken().Span.End;
            var modifiers = _modifiers.Where(m => m.Key >= previous && m.Key < method.ReturnType.SpanStart).ToArray();
            Clause[] clauses = _clauses.Where(c => c.Anchor == method.ParameterList.CloseParenToken.SpanStart).ToArray();
            bool exclusive = false;
            foreach (ParameterSyntax parameter in method.ParameterList.Parameters)
            {
                int start = parameter.GetFirstToken().GetPreviousToken().Span.End;
                if (parameter.Type != null && _exclusive.Cast<int?>().FirstOrDefault(x =>
                    x >= start && x < parameter.Type.SpanStart) is int position)
                {
                    _changes.Add(new Change(position, "exclusive".Length, "[global::Zephyr.Exclusive]"));
                    exclusive = true;
                }
            }

            NamedRefinements? refinements = BindRefinements(method);
            if (modifiers.Length == 0 && clauses.Length == 0 && !exclusive && refinements == null)
            {
                continue;
            }

            foreach ((int position, string modifier) in modifiers)
            {
                _changes.Add(new Change(position, modifier.Length, ""));
            }

            // Preserve duplicate modifiers as duplicate attributes so Roslyn
            // reports a diagnostic instead of quietly dropping a token.
            const string Verified = "[global::Zephyr.Verified] ";
            string attributes = modifiers.Length == 0 ? Verified : string.Concat(modifiers.Select(m => m.Value switch
            {
                "model" => "[global::Zephyr.Verified, global::Zephyr.Model] ",
                "lemma" => "[global::Zephyr.Verified, global::Zephyr.Lemma, " +
                    "global::System.Diagnostics.Conditional(\"ZEPHYR_SPECIFICATIONS_ONLY\")] ",
                _ => Verified
            }));
            if (refinements?.IsDefinition == true)
            {
                attributes += "[global::Zephyr.Model, global::Zephyr.Refinement] ";
            }

            _changes.Add(new Change(method.SpanStart, 0, attributes));
            if (refinements != null)
            {
                _changes.AddRange(refinements.Replacements);
            }

            bool hasImplicitClauses = refinements?.Contracts.Count > 0;
            if (clauses.Length == 0 && !hasImplicitClauses || method.Body is null && method.ExpressionBody is null)
            {
                continue;
            }

            if (hasImplicitClauses)
            {
                _changes.Add(new Change(method.ParameterList.CloseParenToken.Span.End, 0, " { "));
                _changes.AddRange(refinements!.Contracts);
            }

            for (int i = 0; i < clauses.Length; i++)
            {
                ExpandClause(clauses[i], refinements?.ResultType ?? method.ReturnType.ToString(), i == 0 && !hasImplicitClauses);
            }

            if (method.Body is { } body)
            {
                _changes.Add(new Change(body.OpenBraceToken.SpanStart, 1, ""));
            }
            else
            {
                SyntaxToken arrow = method.ExpressionBody!.ArrowToken;
                _changes.Add(new Change(arrow.SpanStart, 2, method.ReturnType.ToString() == "void" ? "" : "return "));
                _changes.Add(new Change(method.SemicolonToken.Span.End, 0, " }"));
            }
        }
    }

    // Keep a plain C# initializer so scope, type inference and ref safety are
    // Roslyn's rules. The following marker is erased, including its argument.
    private void ExpandOwnership(SyntaxNode root)
    {
        foreach (LocalDeclarationStatementSyntax local in root.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
        {
            int previous = local.GetFirstToken().GetPreviousToken().Span.End;
            if (local.Declaration.Variables is not [{ Initializer: not null } variable] || local.SemicolonToken.IsMissing)
            {
                continue;
            }

            foreach ((int position, string modifier) in _ownership.Where(m => m.Key >= previous && m.Key < local.SpanStart))
            {
                string name = modifier == "move" ? "Move" : "Borrow";
                _changes.Add(new Change(position, modifier.Length, ""));
                _changes.Add(new Change(local.Span.End, 0, $" global::Zephyr.Contract.{name}({variable.Identifier.Text});"));
            }
        }
    }

    private void ExpandClause(Clause clause, string? returnType, bool first)
    {
        SyntaxToken keyword = _tokens[clause.Keyword];
        string name = char.ToUpperInvariant(keyword.Text[0]) + keyword.Text[1..];
        string prefix = (first ? "{ " : "") + "global::Zephyr.Contract." + name + "(";
        int expressionStart = clause.Keyword + 1;
        if (keyword.Text == "ensures" && expressionStart + 2 < clause.End &&
            _tokens[expressionStart].Text == "on" && _tokens[expressionStart + 1].Text == "throw" &&
            _tokens[expressionStart + 2].Text == "(")
        {
            int start = expressionStart + 3;
            int close = Array.FindIndex(_tokens, start, clause.End - start, t => t.Text == ")");
            if (close <= start || close == clause.End - 1)
            {
                return;
            }

            prefix = (first ? "{ " : "") + "global::Zephyr.Contract.EnsuresOnThrow<";
            for (int i = expressionStart; i < start; i++)
            {
                _changes.Add(new Change(_tokens[i].SpanStart, _tokens[i].Span.Length, ""));
            }

            _changes.Add(new Change(_tokens[close].SpanStart, _tokens[close].Span.Length, ">("));
            expressionStart = close + 1;
        }
        else if (keyword.Text == "depends")
        {
            prefix = (first ? "{ " : "") + "global::Zephyr.Contract.DependsOn(";
            SyntaxToken on = _tokens[expressionStart++];
            _changes.Add(new Change(on.SpanStart, on.Span.Length, ""));
        }
        else if (keyword.Text == "throws")
        {
            int when = Array.FindIndex(_tokens, expressionStart, clause.End - expressionStart, t => t.Text == "when");
            if (when <= expressionStart || when == clause.End - 1)
            {
                return; // Preserve malformed syntax for the regular C# diagnostics.
            }

            prefix = (first ? "{ " : "") + "global::Zephyr.Contract.ThrowsWhen<";
            _changes.Add(new Change(_tokens[when].SpanStart, _tokens[when].Span.Length, ">("));
            expressionStart = when + 1;
        }

        _changes.Add(new Change(keyword.SpanStart, keyword.Span.Length, prefix));
        SyntaxToken last = _tokens[clause.End - 1];
        int end = last.Text == ";" ? last.SpanStart : last.Span.End;
        _changes.Add(new Change(end, last.Text == ";" ? 1 : 0, ");"));

        ExpandTerms(expressionStart, clause.End, returnType);
    }

    private void ExpandTerms(int expressionStart, int end, string? returnType)
    {
        for (int i = expressionStart; i < end; i++)
        {
            SyntaxToken token = _tokens[i];
            // ParseTokens exposes the two dots of a range separately.
            // A bound in a[..result] is an expression, unlike a.result.
            if (_tokens[i - 1].Text == "." && (i < 2 || _tokens[i - 2].Text != "." ||
                _tokens[i - 2].Span.End != _tokens[i - 1].SpanStart))
            {
                continue;
            }

            if (token.Text is "forall" or "exists" && TryExpandQuantifier(i, end))
            {
                i += 3; // Skip the binder and continue inside the domain.
            }
            else if (token.Text == "result" && returnType is not null)
            {
                _changes.Add(new Change(token.SpanStart, token.Span.Length, $"global::Zephyr.Contract.Result<{returnType}>()"));
            }
            else if (token.Text == "old" && _tokens[i + 1].Text == "(")
            {
                _changes.Add(new Change(token.SpanStart, token.Span.Length, "global::Zephyr.Contract.Old"));
            }
            else if (token.Text == "iteration" && _tokens[i + 1].Text == "(")
            {
                _changes.Add(new Change(token.SpanStart, token.Span.Length, "global::Zephyr.Contract.Iteration"));
            }
        }
    }

    private SourceDocument Finish(string path, CSharpParseOptions options, SourceDocument? original = null)
    {
        var text = new StringBuilder();
        var offsets = new List<int>();
        var expansions = new List<SourceDocument.Expansion>();
        int cursor = 0;
        foreach (Change edit in _changes.OrderBy(change => change.Start))
        {
            if (cursor > edit.Start)
            {
                // Invalid overlapping syntax. The original token stream will produce diagnostics.
                return new SourceDocument(path, _text, _text, null, options, original: original);
            }

            CopyTo(edit.Start);
            if (edit.Origin is { } origin)
            {
                expansions.Add(new SourceDocument.Expansion(new TextSpan(text.Length, edit.Replacement.Length),
                    origin, edit.Description!));
            }

            text.Append(edit.Replacement);
            for (int i = 0; i < edit.Replacement.Length; i++)
            {
                offsets.Add(edit.Start + Math.Min(i, Math.Max(0, edit.Length - 1)));
            }

            cursor += edit.Length;
        }

        CopyTo(_text.Length);
        offsets.Add(_text.Length);
        return new SourceDocument(path, _text, text.ToString(), offsets.ToArray(), options, [.. expansions], original);

        void CopyTo(int end)
        {
            text.Append(_text, cursor, end - cursor);
            while (cursor < end)
            {
                offsets.Add(cursor++);
            }
        }
    }
}
