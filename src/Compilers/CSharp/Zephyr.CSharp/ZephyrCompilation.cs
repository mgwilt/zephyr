using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Zephyr.Analyzers;

namespace Zephyr.CSharp;

/// <summary>An immutable compilation with the exact set of source files used for verification.</summary>
public sealed class ZephyrCompilation
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> s_references = new(CreateReferences);
    private readonly ImmutableDictionary<SyntaxTree, SourceDocument> _sources;
    private readonly ImmutableDictionary<SyntaxTree, SourceDocument> _originals;
    private readonly ImmutableDictionary<SyntaxTree, SourceDocument> _bound;
    private readonly CSharpCompilation _input;
    private readonly GeneratorDriver _driver;

    private ZephyrCompilation(CSharpCompilation compilation, ImmutableDictionary<SyntaxTree, SourceDocument> sources,
        ImmutableArray<ZephyrLibrary> libraries, GeneratorDriver? driver = null)
    {
        _input = compilation;
        _originals = sources;
        Libraries = libraries;
        // Resolve all annotations against the same declaration snapshot.
        // The unbound trees remain available for edits that add, remove or
        // change the storage type of a rule in another document.
        var bound = sources.ToBuilder();
        foreach (SyntaxTree tree in _input.SyntaxTrees)
        {
            SourceDocument document = DialectParser.BindImports(sources[tree], _input);
            if (document.Tree != tree)
            {
                compilation = compilation.ReplaceSyntaxTree(tree, document.Tree);
                sources = sources.SetItem(document.Tree, document);
                bound[tree] = document;
            }
        }

        _bound = bound.ToImmutable();
        foreach (ZephyrLibrary library in libraries)
        {
            // Diagnostics and specification expansion may originate in a callee.
            sources = sources.SetItems(library.Source._sources);
        }

        _sources = sources;
        driver ??= CSharpGeneratorDriver.Create([new EntryPointGenerator().AsSourceGenerator()],
            parseOptions: (CSharpParseOptions?)compilation.SyntaxTrees.FirstOrDefault()?.Options);
        _driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation updated, out var diagnostics);
        GeneratorDiagnostics = diagnostics;
        Compilation = (CSharpCompilation)updated;
    }

    public CSharpCompilation Compilation { get; }
    public ImmutableArray<ZephyrLibrary> Libraries { get; }
    public static ImmutableArray<MetadataReference> DefaultReferences => s_references.Value;
    public ImmutableArray<Diagnostic> GeneratorDiagnostics { get; }
    public IEnumerable<SourceDocument> Inputs => _input.SyntaxTrees.Select(tree => _originals[tree]);
    public IEnumerable<SourceDocument> Sources => _input.SyntaxTrees.Select(tree => _bound[tree]);

    /// <summary>Get the document whose tree and source map are used by this compilation.</summary>
    public SourceDocument Resolve(SourceDocument document) => _bound[document.Original.Tree];

    /// <summary>Use the same deterministic C# settings for CLI, library and virtual source inputs.</summary>
    public static CSharpCompilationOptions CreateOptions(OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary,
        bool checkOverflow = false) =>
        new(outputKind, optimizationLevel: OptimizationLevel.Release, deterministic: true,
            checkOverflow: checkOverflow, nullableContextOptions: NullableContextOptions.Enable);

    public static ZephyrCompilation Create(
        IEnumerable<SourceDocument> sources,
        string assemblyName = "VerifiedLibrary",
        CSharpCompilationOptions? options = null,
        IEnumerable<MetadataReference>? references = null,
        IEnumerable<ZephyrLibrary>? libraries = null)
    {
        SourceDocument[] documents = sources.Select(document => document.Original).ToArray();
        ImmutableArray<ZephyrLibrary> imports = libraries?.ToImmutableArray() ?? [];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { assemblyName };
        foreach (ZephyrLibrary library in imports)
        {
            if (!names.Add(library.Name))
            {
                throw new ArgumentException($"Duplicate assembly name '{library.Name}' in verified references.", nameof(libraries));
            }
        }

        options ??= CreateOptions();
        CSharpCompilation compilation = CSharpCompilation.Create(assemblyName,
            documents.Select(document => document.Tree),
            (references ?? DefaultReferences).Concat(imports.Select(library => library.Reference)), options);
        return new ZephyrCompilation(compilation, documents.ToImmutableDictionary(document => document.Tree), imports);
    }

    public ZephyrCompilation Replace(SourceDocument previous, SourceDocument replacement) =>
        new(_input.ReplaceSyntaxTree(previous.Original.Tree, replacement.Original.Tree),
            _originals.Remove(previous.Original.Tree).Add(replacement.Original.Tree, replacement.Original), Libraries, _driver);

    public SourceLocation Map(Location location)
    {
        if (location.SourceTree is not { } tree || !_sources.TryGetValue(tree, out SourceDocument? document))
        {
            return SourceLocation.None;
        }

        LinePositionSpan range = document.GetRange(location.SourceSpan);
        LinePosition start = range.Start;
        LinePosition end = range.End;
        return new SourceLocation(document.Path, start.Line + 1, start.Character + 1, end.Line + 1, end.Character + 1);
    }

    public string OriginalText(SyntaxNode node) => _sources[node.SyntaxTree].GetText(node.Span);

    private static ImmutableArray<MetadataReference> CreateReferences()
    {
        string runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return FrameworkAssemblies(runtime)
            .Order(StringComparer.Ordinal)
            .Append(typeof(VerifiedAttribute).Assembly.Location)
            .Select(path => MetadataReference.CreateFromFile(path))
            .ToImmutableArray<MetadataReference>();
    }

    // On Windows the shared runtime also contains native DLLs with
    // System.* names. Roslyn requires a managed metadata directory.
    internal static IEnumerable<string> FrameworkAssemblies(string runtime) =>
        Directory.EnumerateFiles(runtime, "*.dll")
            .Where(path => Path.GetFileName(path) is "mscorlib.dll" or "netstandard.dll" or "System.dll" ||
                Path.GetFileName(path).StartsWith("System.", StringComparison.Ordinal))
            .Where(HasMetadata);

    private static bool HasMetadata(string path)
    {
        try
        {
            using var image = new PEReader(File.OpenRead(path));
            return image.HasMetadata;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }
}

/// <summary>One-based UTF-16 positions in the original file, with an exclusive end.</summary>
public sealed record SourceLocation(string Path, int Line, int Column, int EndLine, int EndColumn)
{
    public static SourceLocation None { get; } = new("", 0, 0, 0, 0);
}
