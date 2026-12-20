using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Zephyr.CSharp;

namespace Zephyr.CommandLine;

internal sealed record LibraryInput(string Name, string ImageSha256, string BundleSha256);

internal sealed record LibrarySet(ImmutableArray<MetadataReference> References,
    ImmutableArray<ZephyrLibrary> Libraries, ImmutableArray<LibraryInput> Inputs);

internal sealed record LibrarySource(string Path, string Text);

/// <summary>
/// Portable inputs for rechecking a referenced DLL. Contains no proof results.
/// Only command-line and MSBuild inputs authorize reading files. Names and source
/// locations inside the document are never resolved against the file system.
/// </summary>
internal sealed record LibraryBundle(string Schema, string Name, string ImageSha256,
    string Language, bool CheckedArithmetic, ImmutableArray<string> Symbols,
    ImmutableArray<LibrarySource> Sources, ImmutableArray<EvidenceFile> References,
    ImmutableArray<LibraryInput> Dependencies)
{
    public const string Extension = ".zephyr.json";
    private const string CurrentSchema = "zephyr.library/v1";
    private static readonly JsonSerializerOptions s_json = new(Output.Json)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    private sealed record Provider(string Path, LibraryBundle Bundle, LibraryInput Input, ImmutableArray<byte> Image);

    internal static IEnumerable<EvidenceFile> ReferenceFiles(ZephyrCompilation input) =>
        input.Compilation.References.Where(r => !input.Libraries.Any(l => ReferenceEquals(l.Reference, r)))
            .Select(r => r.Display!).Order(StringComparer.Ordinal).Select(EvidenceFile.FromFile);

    public static LibraryBundle Create(ZephyrCompilation input, ImmutableArray<byte> image, ImmutableArray<LibraryInput> dependencies)
    {
        CSharpCompilation compilation = input.Compilation;
        using var pe = new PEReader(image);
        MetadataReader reader = pe.GetMetadataReader();
        AssemblyDefinition assembly = reader.GetAssemblyDefinition();
        AssemblyIdentity identity = compilation.Assembly.Identity;
        if (identity.Name != reader.GetString(assembly.Name) || identity.Version != assembly.Version ||
            identity.CultureName != reader.GetString(assembly.Culture) ||
            !identity.PublicKey.AsSpan().SequenceEqual(reader.GetBlobBytes(assembly.PublicKey)))
        {
            throw new ArgumentException("The export's assembly identity must match its compilation.");
        }

        var parse = (CSharpParseOptions)compilation.SyntaxTrees.First().Options;
        return new LibraryBundle(CurrentSchema, identity.Name, Digest(image.AsSpan()), parse.LanguageVersion.ToString(),
            compilation.Options.CheckOverflow, [.. parse.PreprocessorSymbolNames.Order(StringComparer.Ordinal)],
            [.. input.Sources.Select(s => new LibrarySource(s.Path, s.Text.ToString()))], [.. ReferenceFiles(input)], dependencies);
    }

    public static LibrarySet Resolve(IEnumerable<string> paths, ImmutableArray<MetadataReference> references)
    {
        var providers = new Dictionary<string, Provider>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
        {
            Provider provider = Read(path);
            if (!providers.TryAdd(provider.Input.Name, provider))
            {
                throw new ArgumentException($"Duplicate verified library '{provider.Input.Name}'.");
            }
        }

        // The SDK normally compiles against a reference assembly. For verified
        // references, bind Roslyn directly to the implementation bytes instead.
        ImmutableArray<MetadataReference> ordinary = [.. references.Where(r =>
            !providers.ContainsKey(Path.GetFileNameWithoutExtension(r.Display!)))];
        var available = ordinary.ToDictionary(r => EvidenceFile.FromFile(r.Display!));
        var resolved = new Dictionary<string, ZephyrLibrary>(StringComparer.OrdinalIgnoreCase);
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = providers.Values.OrderBy(p => p.Input.Name, StringComparer.Ordinal).ToArray();
        return new LibrarySet(ordinary, [.. ordered.Select(p => Load(p.Input))], [.. ordered.Select(p => p.Input)]);

        ZephyrLibrary Load(LibraryInput request)
        {
            if (!providers.TryGetValue(request.Name, out Provider? provider) || request != provider.Input)
            {
                throw new ArgumentException($"Missing or changed dependency '{request.Name}'. Supply its exact --library DLL and companion file.");
            }

            if (resolved.TryGetValue(request.Name, out ZephyrLibrary? existing))
            {
                return existing;
            }

            if (!active.Add(request.Name) || active.Count >= 64)
            {
                throw new ArgumentException($"Invalid library dependency graph at '{request.Name}'.");
            }

            LibraryBundle bundle = provider.Bundle;
            var parse = new CSharpParseOptions(LanguageVersion.CSharp14, preprocessorSymbols: bundle.Symbols);
            var settings = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, checkOverflow: bundle.CheckedArithmetic,
                optimizationLevel: OptimizationLevel.Release, nullableContextOptions: NullableContextOptions.Enable, deterministic: true);
            ZephyrCompilation source = ZephyrCompilation.Create(
                bundle.Sources.Select(s => SourceDocument.Parse(s.Path, s.Text, parse)), bundle.Name, settings,
                bundle.References.Select(r => available.TryGetValue(r, out MetadataReference? reference) ? reference :
                    throw new ArgumentException($"Reference '{r.Path}' for '{bundle.Name}' is absent or has changed. Rebuild with matching references.")),
                bundle.Dependencies.Select(Load));
            var library = new ZephyrLibrary(source, provider.Image, provider.Path);
            resolved.Add(request.Name, library);
            active.Remove(request.Name);
            return library;
        }
    }

    // A producer replaces two files. Check both byte streams on a watch
    // rescan even if file sizes and modification times were preserved.
    public static bool Unchanged(IEnumerable<string> paths, ImmutableArray<LibraryInput> inputs)
    {
        foreach (string path in paths)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (inputs.FirstOrDefault(i => i.Name == name) is not { } previous ||
                DigestFile(path) != previous.ImageSha256 || DigestFile(path + Extension) != previous.BundleSha256)
            {
                return false;
            }
        }

        return true;

        static string DigestFile(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
    }

    private static Provider Read(string path)
    {
        if (!path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("--library requires an implementation DLL.");
        }

        string file = Path.GetFullPath(path);
        byte[] data = File.ReadAllBytes(file + Extension);
        LibraryBundle? bundle = JsonSerializer.Deserialize<LibraryBundle>(data, s_json);
        if (bundle == null || bundle.Schema != CurrentSchema || bundle.Language != nameof(LanguageVersion.CSharp14) ||
            bundle.Name != Path.GetFileNameWithoutExtension(file) || string.IsNullOrWhiteSpace(bundle.Name) ||
            ZephyrCompilation.DefaultReferences.Any(r =>
                string.Equals(Path.GetFileNameWithoutExtension(r.Display), bundle.Name, StringComparison.OrdinalIgnoreCase)) ||
            bundle.Sources.IsDefaultOrEmpty || bundle.Sources.Any(s => s == null || string.IsNullOrWhiteSpace(s.Path)) ||
            bundle.Sources.Select(s => s.Path).Distinct(Inputs.PathComparer).Count() != bundle.Sources.Length ||
            bundle.Symbols.IsDefault || bundle.Symbols.Any(string.IsNullOrWhiteSpace) ||
            bundle.References.IsDefaultOrEmpty || bundle.References.Any(r => r == null) ||
            bundle.Dependencies.IsDefault || bundle.Dependencies.Any(d => d == null))
        {
            throw new ArgumentException($"Invalid library companion file '{file + Extension}'.");
        }

        var image = ImmutableArray.Create(File.ReadAllBytes(file));
        if (bundle.ImageSha256 != Digest(image.AsSpan()))
        {
            throw new ArgumentException($"Assembly '{file}' differs from its library companion file. Rebuild the producer.");
        }

        return new Provider(file, bundle, new LibraryInput(bundle.Name, bundle.ImageSha256, Digest(data)), image);
    }

    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
