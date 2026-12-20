using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Zephyr.CSharp;

internal sealed partial class DialectParser
{
    // Keep operands in source order, including calls to old and result.
    // Replace only the binder punctuation and let Roslyn bind the lambda.
    //   forall(x in items => P)               ForAll(items, x => P)
    //   exists(i in a..b, xs = data => P)     Exists(a, b, data, (i, xs) => P)
    private bool TryExpandQuantifier(int start, int end)
    {
        if (start + 5 >= end || _tokens[start + 1].Text != "(" ||
            !IsBinder(start + 2) || _tokens[start + 3].Text != "in")
        {
            return false;
        }

        int depth = 0;
        int range = -1;
        int arrow = -1;
        var aliases = new List<int>();
        for (int i = start + 4; i < end; i++)
        {
            string token = _tokens[i].Text;
            if (depth == 0)
            {
                if (token == "=>")
                {
                    arrow = i;
                    break;
                }

                if (token == "." && i + 1 < end && _tokens[i + 1].Text == "." &&
                    _tokens[i].Span.End == _tokens[i + 1].SpanStart)
                {
                    if (range != -1 || aliases.Count != 0 || i == start + 4)
                    {
                        return false;
                    }

                    range = i++;
                    continue;
                }

                if (token == ",")
                {
                    if (range < 0 || i == range + 2 || aliases.Count == 2 ||
                        i + 2 >= end || !IsBinder(i + 1) || _tokens[i + 2].Text != "=")
                    {
                        return false;
                    }

                    aliases.Add(i + 1);
                }
            }

            depth += token switch { "(" or "[" or "{" => 1, ")" or "]" or "}" => -1, _ => 0 };
            if (depth < 0)
            {
                return false;
            }
        }

        if (arrow <= start + 4 || arrow == range + 2)
        {
            return false; // Leave malformed input intact for C# diagnostics.
        }

        // Leave an ordinary lambda in expression contexts that the
        // discovery pass still parses, such as a proof argument.
        Mask(TextSpan.FromBounds(_tokens[start + 3].SpanStart, _tokens[arrow].SpanStart));
        string method = _tokens[start].Text == "forall" ? "ForAll" : "Exists";
        Replace(start, "global::Zephyr.Contract." + method);
        string names = _tokens[start + 2].Text;
        Replace(start + 2, "");
        Replace(start + 3, "");
        if (range != -1)
        {
            Replace(range, ",");
            Replace(range + 1, "");
        }

        foreach (int alias in aliases)
        {
            names += ", " + _tokens[alias].Text;
            Replace(alias, "");
            Replace(alias + 1, "");
        }

        Replace(arrow, ", (" + names + ") =>");
        return true;

        // An unescaped result in a postcondition always denotes the
        // enclosing method's return value. Allow @result as a binder.
        bool IsBinder(int index) =>
            _tokens[index].IsKind(SyntaxKind.IdentifierToken) && _tokens[index].Text != "result";

        void Replace(int index, string text)
        {
            SyntaxToken token = _tokens[index];
            _changes.Add(new Change(token.SpanStart, token.Span.Length, text));
        }
    }
}
