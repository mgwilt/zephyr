using System.ComponentModel;

namespace Zephyr.Mcp;

internal sealed record VirtualSource(
    [property: Description("Relative .cs or .zcs name used only for diagnostics. No file is opened.")]
    string Path,
    [property: Description("Complete UTF-16 C# or Zephyr source text.")]
    string Text);
