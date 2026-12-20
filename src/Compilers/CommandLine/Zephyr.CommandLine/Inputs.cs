using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;

namespace Zephyr.CommandLine;

internal sealed class Inputs
{
    public static StringComparer PathComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static StringComparer OutputComparer { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly CommandOptions _options;
    private readonly List<string> _files = [];
    private readonly List<string> _references = [];
    private readonly List<string> _libraries = [];
    private LibrarySet? _resolved;
    public ImmutableArray<LibraryInput> LibraryInputs { get; private set; } = [];
    public IEnumerable<string> ExternalFiles => _references.Concat(
        _libraries.SelectMany(path => new[] { path, path + LibraryBundle.Extension }));
    private readonly HashSet<string> _symbols = new(StringComparer.Ordinal);
    private bool _checkOverflow;
    private bool _executable;
    private string _name;

    public Inputs(CommandOptions options)
    {
        _options = options;
        _libraries.AddRange(options.Libraries);
        _name = options.WritesAssembly ? Path.GetFileNameWithoutExtension(options.Output!) :
            options.Binary != null && options.Target == null ? Path.GetFileNameWithoutExtension(options.Binary) : "VerifiedLibrary";
        _symbols.UnionWith(options.Defines);
        _checkOverflow = options.CheckedArithmetic;
        _executable = options.Executable && !options.NativeExecutable;
        if (options.BuildRequest != null)
        {
            ReadRequest(options.BuildRequest);
        }
        else
        {
            _files.AddRange(options.Inputs);
        }

        if (_symbols.Contains("ZEPHYR_SPECIFICATIONS_ONLY"))
        {
            throw new ArgumentException("ZEPHYR_SPECIFICATIONS_ONLY is reserved. Specifications must be erased.");
        }

        if (_executable && options.Export)
        {
            throw new ArgumentException("A library export requires output kind Library.");
        }
    }

    public ZephyrCompilation Load(ZephyrCompilation? previous = null)
    {
        string[] paths = _files.SelectMany(Expand).Select(Path.GetFullPath)
            .Distinct(PathComparer).Order(StringComparer.Ordinal).ToArray();
        if (paths.Length == 0)
        {
            throw new ArgumentException("No C# or Zephyr source files were found.");
        }

        var parse = new CSharpParseOptions(LanguageVersion.CSharp14, preprocessorSymbols: _symbols);
        var existing = previous?.Sources.ToDictionary(doc => doc.Path, PathComparer) ?? new(PathComparer);
        var documents = new List<SourceDocument>();
        bool replace = previous != null && paths.Length == existing.Count;
        foreach (string fullPath in paths)
        {
            string path = _options.BuildRequest == null
                ? Path.GetRelativePath(Environment.CurrentDirectory, fullPath).Replace('\\', '/') : fullPath;
            string text = File.ReadAllText(fullPath);
            if (existing.TryGetValue(path, out SourceDocument? document) && document.Text.ToString() == text)
            {
                documents.Add(document);
            }
            else
            {
                replace &= document != null;
                documents.Add(SourceDocument.Parse(path, text, parse));
            }
        }

        if (replace && (_libraries.Count == 0 || _resolved != null &&
            previous!.Libraries.SequenceEqual(_resolved.Libraries) &&
            ReadLibraries(() => LibraryBundle.Unchanged(_libraries, _resolved.Inputs))))
        {
            ZephyrCompilation next = previous!;
            foreach (SourceDocument document in documents.Where(doc => !ReferenceEquals(doc, existing[doc.Path])))
            {
                next = next.Replace(existing[document.Path], document);
            }

            return next;
        }

        var options = new CSharpCompilationOptions(_executable ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: OptimizationLevel.Release, deterministic: true, checkOverflow: _checkOverflow,
            nullableContextOptions: NullableContextOptions.Enable);
        ImmutableArray<MetadataReference> references = _references.Count == 0 ? ZephyrCompilation.DefaultReferences :
            [.. _references.Distinct(PathComparer).Select(path => MetadataReference.CreateFromFile(path))];
        if (_libraries.Count == 0 || _options.Command == "lower")
        {
            return ZephyrCompilation.Create(documents, _name, options, references);
        }

        _resolved = ReadLibraries(() => LibraryBundle.Resolve(_libraries, references));
        LibraryInputs = _resolved.Inputs;
        return ZephyrCompilation.Create(documents, _name, options, _resolved.References, _resolved.Libraries);
    }

    internal sealed class LibraryInputException(Exception inner) : IOException(inner.Message, inner);

    private static T ReadLibraries<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or
            BadImageFormatException or System.Text.Json.JsonException)
        {
            throw new LibraryInputException(exception);
        }
    }

    private void ReadRequest(string request)
    {
        var settings = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(request))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            int separator = line.IndexOf('=');
            if (separator <= 0)
            {
                throw new ArgumentException("Malformed MSBuild request.");
            }

            string key = line[..separator];
            string value = line[(separator + 1)..];
            if (key is not ("source" or "reference" or "library" or "define") && !settings.Add(key))
            {
                throw new ArgumentException($"Repeated MSBuild request setting '{key}'.");
            }

            switch (key)
            {
                case "source": _files.Add(value); break;
                case "reference": _references.Add(value); break;
                case "library": _libraries.Add(value); break;
                case "define": _symbols.UnionWith(value.Split([';', ','], StringSplitOptions.RemoveEmptyEntries)); break;
                case "checked" when bool.TryParse(value, out bool enabled): _checkOverflow = enabled; break;
                case "name" when !string.IsNullOrWhiteSpace(value): _name = value; break;
                case "output" when value.Equals("Library", StringComparison.OrdinalIgnoreCase):
                    _executable = false;
                    break;
                case "output" when value.Equals("Exe", StringComparison.OrdinalIgnoreCase) ||
                                   value.Equals("WinExe", StringComparison.OrdinalIgnoreCase):
                    _executable = true;
                    break;
                default: throw new ArgumentException($"Invalid MSBuild request setting '{key}'.");
            }
        }
    }

    private static IEnumerable<string> Expand(string path)
    {
        if (Directory.Exists(path))
        {
            foreach (string file in Directory.EnumerateFiles(path).Where(IsSource))
            {
                yield return file;
            }

            foreach (string folder in Directory.EnumerateDirectories(path))
            {
                string name = Path.GetFileName(folder);
                if (name.StartsWith('.') || name is "bin" or "obj" or "artifacts" or "node_modules" ||
                    File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                foreach (string file in Expand(folder))
                {
                    yield return file;
                }
            }
        }
        else if (File.Exists(path) && IsSource(path))
        {
            yield return path;
        }
        else
        {
            throw new ArgumentException($"Expected an existing .cs file, .zcs file or source folder. Received '{path}'.");
        }
    }

    private static bool IsSource(string path) =>
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".zcs", StringComparison.OrdinalIgnoreCase);
}
