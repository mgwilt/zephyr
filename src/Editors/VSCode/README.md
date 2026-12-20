# Zephyr for C#

Open a `.zcs` file to check verified C# methods as you edit. The bundled language server requires the **.NET 10 runtime** with `dotnet` on your path. The extension starts the verifier only in trusted workspaces.

```csharp
static class Budget
{
    static verified int Grant(int available, int requested)
        requires available >= 0 && requested >= 0;
        ensures result >= 0 && result <= available;
        => System.Math.Min(available, requested);
}
```

Change `Min` to `Max`. The Problems panel shows a failing return path, an input that reaches it and the original contract. Restore `Min` and hover over `Grant` to inspect the successful proof. Use `verified`, `checkedkernel` or `invariant` snippets to add another method or a loop.

Use the `refinement` snippet to define a named bound. Hover over an annotation such as `Within<budget>` and use **Go to Definition** to inspect the rule. The `refined` snippet constrains a local and `throwspost` describes a guarantee on an exceptional exit.

Use `exists` to search for a matching element or `forall` to check a range of indices. The range snippet supplies a span as a lambda parameter so you can compare neighboring entries. Hover over either keyword to check the rule for empty inputs.

* Use **Zephyr: Pin Verified Contracts** to guard the current successful buffer, or **Zephyr: Pin Contracts from Reviewed File** to load a trusted lock. A pin covers the active verification group. The status bar shows its digest. Changing an approved clause produces `ZPH3001` with the changes. Use **Zephyr: Clear Pinned Contracts** to release the pin. Pins survive a language server restart in this window. Repin when changing grouping or reloading the window.
* The server checks each open Zephyr document independently by default. Enable `zephyr.groupByFolder` to bind open files from one folder together.
* Enable `zephyr.checkIl` to check the emitted CIL for the managed subset, including verified calls, named tuples, readonly records, buffers and sequential loops.
* Set `zephyr.serverPath` at machine scope to an absolute Zephyr executable or `zephyr.dll` for a local build. Use **Zephyr: Restart Language Server** after rebuilding it.

The server uses open buffers and framework references. Run the Zephyr CLI or SDK build with your project's references, verification scope and reviewed lock for merge decisions.
