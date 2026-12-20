using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Zephyr.CSharp;

/// <summary>
/// A referenced implementation and the source to check against it. Construction
/// grants no verification status. The verifier always checks both inputs again.
/// </summary>
public sealed class ZephyrLibrary
{
    public ZephyrLibrary(ZephyrCompilation source, ImmutableArray<byte> image, string? displayPath = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Compilation.Options.OutputKind != OutputKind.DynamicallyLinkedLibrary || image.IsDefaultOrEmpty)
        {
            throw new ArgumentException("A verified reference requires library sources and a nonempty implementation DLL.");
        }

        Source = source;
        Image = image;
        Reference = MetadataReference.CreateFromImage(image, filePath: displayPath);
    }

    public string Name => Source.Compilation.AssemblyName!;
    public ZephyrCompilation Source { get; }
    public ImmutableArray<byte> Image { get; }
    public PortableExecutableReference Reference { get; }
}
