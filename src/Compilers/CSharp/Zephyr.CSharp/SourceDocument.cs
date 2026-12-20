using System;
using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Zephyr.CSharp;

/// <summary>Source text, its Roslyn representation and the reverse map for Zephyr syntax.</summary>
public sealed class SourceDocument
{
    private readonly int[]? _offsets;
    private readonly ImmutableArray<Expansion> _expansions;

    // Synthetic contracts appear after a signature in lowered C#, while
    // their diagnostic belongs on a type in that signature. Keep this
    // one-to-many mapping separate from the monotone editor offset map.
    internal readonly record struct Expansion(TextSpan Generated, TextSpan Origin, string Description);

    internal SourceDocument(string path, string source, string lowered, int[]? offsets, CSharpParseOptions options,
        ImmutableArray<Expansion> expansions = default, SourceDocument? original = null)
    {
        Text = SourceText.From(source, Encoding.UTF8);
        Tree = CSharpSyntaxTree.ParseText(SourceText.From(lowered, Encoding.UTF8), options, path);
        _offsets = offsets;
        _expansions = expansions.IsDefault ? [] : expansions;
        Original = original ?? this;
    }

    public SourceText Text { get; }
    public SyntaxTree Tree { get; }
    public string Path => Tree.FilePath;
    internal SourceDocument Original { get; }
    internal bool IsDialect => _offsets != null;
    internal int GetOriginalOffset(int generated) => _offsets == null ? generated : _offsets[generated];

    /// <summary>Get the lowered predicate for a refinement annotation at the given source position.</summary>
    public TextSpan? GetRefinementExpansion(int original)
    {
        foreach (Expansion expansion in _expansions)
        {
            if (expansion.Origin.Contains(original))
            {
                return expansion.Generated;
            }
        }

        return null;
    }

    /// <summary>Parse a Zephyr buffer even when the editor has not assigned a file extension.</summary>
    public static SourceDocument ParseDialect(string path, string text, CSharpParseOptions? options = null) =>
        DialectParser.Parse(path, text, options ?? new CSharpParseOptions(LanguageVersion.CSharp14));

    public static SourceDocument Parse(string path, string text, CSharpParseOptions? options = null)
    {
        options ??= new CSharpParseOptions(LanguageVersion.CSharp14);
        return path.EndsWith(".zcs", StringComparison.OrdinalIgnoreCase)
            ? DialectParser.Parse(path, text, options)
            : new SourceDocument(path, text, text, null, options);
    }

    public LinePosition GetPosition(int offset) =>
        Text.Lines.GetLinePosition(_offsets is null ? offset : _offsets[offset]);

    /// <summary>Find the first generated token position corresponding to an original UTF-16 offset.</summary>
    public int GetGeneratedOffset(int original)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(original);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(original, Text.Length);
        if (_offsets == null)
        {
            return original;
        }

        int low = 0;
        int high = _offsets.Length - 1;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (_offsets[middle] < original)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private Expansion? FindExpansion(TextSpan span)
    {
        foreach (Expansion expansion in _expansions)
        {
            if (expansion.Generated.Contains(span))
            {
                return expansion;
            }
        }

        return null;
    }

    internal LinePositionSpan GetRange(TextSpan span) =>
        FindExpansion(span) is { } expansion ? Text.Lines.GetLinePositionSpan(expansion.Origin) :
        new LinePositionSpan(GetPosition(span.Start), GetPosition(span.End));

    public string GetText(TextSpan span)
    {
        if (span.IsEmpty)
        {
            return string.Empty;
        }

        if (_offsets is null)
        {
            return Text.ToString(span);
        }

        if (FindExpansion(span) is { } expansion)
        {
            return expansion.Description;
        }

        int start = _offsets[span.Start];
        return Text.ToString(TextSpan.FromBounds(start, Math.Clamp(_offsets[span.End - 1] + 1, start, Text.Length)));
    }
}
