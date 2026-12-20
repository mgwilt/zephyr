using System;
using System.Text.Json;
using Microsoft.CodeAnalysis.Text;
using Zephyr.CSharp;

namespace Zephyr.LanguageServer;

internal sealed record OpenDocument(string Uri, int Version, SourceDocument Source, bool IsZephyr)
{
    public string Scope(bool groupByFolder) => groupByFolder && Uri.StartsWith("file://", StringComparison.Ordinal) ?
        Uri[..(Uri.LastIndexOf('/') + 1)] : Uri;

    public static OpenDocument Create(string uri, int version, string text, bool isZephyr = false) =>
        new(uri, version, isZephyr ? SourceDocument.ParseDialect(uri, text) : SourceDocument.Parse(uri, text), isZephyr);

    public OpenDocument Change(int version, JsonElement changes)
    {
        if (version <= Version)
        {
            return this;
        }

        SourceText text = Source.Text;
        foreach (JsonElement edit in changes.EnumerateArray())
        {
            string replacement = edit.GetProperty("text").GetString() ?? throw new ArgumentException("Missing document text.");
            if (!edit.TryGetProperty("range", out JsonElement range))
            {
                text = SourceText.From(replacement);
                continue;
            }

            int start = Offset(text, range.GetProperty("start"));
            int end = Offset(text, range.GetProperty("end"));
            text = text.WithChanges(new TextChange(TextSpan.FromBounds(start, end), replacement));
        }

        return Create(Uri, version, text.ToString(), IsZephyr);
    }

    public int Offset(JsonElement position) => Offset(Source.Text, position);

    private static int Offset(SourceText text, JsonElement position)
    {
        int line = position.GetProperty("line").GetInt32();
        int column = position.GetProperty("character").GetInt32();
        if ((uint)line >= text.Lines.Count || column < 0)
        {
            throw new ArgumentException("Invalid document position.");
        }

        TextLine current = text.Lines[line];
        return current.Start + Math.Min(column, current.Span.Length);
    }
}
