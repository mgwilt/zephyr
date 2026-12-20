# Editing Zephyr

The [VS Code extension](../src/Editors/VSCode) associates `.zcs` with Zephyr C# and includes the CLI, the language server, Roslyn, and managed and native solver libraries. To build it locally, use the .NET 10 SDK and Node.js 24.

```sh
./build.sh -t:Build
npm --prefix src/Editors/VSCode ci --ignore-scripts
npm --prefix src/Editors/VSCode run package
./eng/test-editor.sh
```

The optional last step needs `unzip` and the VS Code command `code` on your path. Set `VSCODE_PATH` to an alternative executable. It opens the extracted VSIX in a new profile, edits an untitled buffer, checks the failing witness and related contract, verifies the repair, pins the contract, rejects a weaker postcondition, restarts the server with that pin, then clears it. The profile is removed after a successful run. On failure the log directory under `artifacts/editor.*` is preserved for diagnosis.

Install `artifacts/zephyr-csharp.vsix` with **Extensions: Install from VSIX…** in the command palette. The installed extension requires the .NET 10 runtime. Open [Regression.zcs](../examples/AgentWorkflow/Regression.zcs) in a trusted workspace and inspect the Problems panel. Jump to the related contract and compare the arithmetic with [Repair.zcs](../examples/AgentWorkflow/Repair.zcs). Hover over the method name to see the proof status, number of obligations and contracts.

Try the `refinement` snippet in a class to introduce a bounded integer. In [Budget.zcs](../examples/AgentAllowance/Policy/Budget.zcs), hover over `Within<budget>` and use **Go to Definition** to find the predicate. With folder grouping enabled this also works for a predicate in another open file. The `refined` snippet adds a predicate to one local. The `throwspost` snippet describes the stored state at an exceptional exit.

## Review unsaved edits

1. Open [Baseline.zcs](../examples/AgentWorkflow/Baseline.zcs) and wait for a successful hover. Run **Zephyr: Pin Verified Contracts**. A lock in the status bar and a short digest in hover identify the pin.
2. Try changing an `ensures` clause to `true`. Even when the weaker goal can be proved, the Problems panel reports `ZPH3001` with the removed and added clauses. Restore the original goal and change the body instead.
3. For a candidate already open, use **Zephyr: Pin Contracts from Reviewed File** and select a trusted [contracts.lock.json](../examples/AgentWorkflow/contracts.lock.json). This reads the file once. Later changes to the file cannot replace this pin. Use **Zephyr: Clear Pinned Contracts** before pinning a different baseline.

A pin covers one document URI, or all open Zephyr files in that folder when grouping is enabled. Changing group membership can invalidate the review. Untitled documents have separate scopes. Closing and reopening the same URI or restarting the language server preserves the pin in this window. Saving under a new URI, changing grouping, or reloading the extension host requires a new pin. The digest is computed from a compact reserialization of the lock. It can differ from a file digest used by CLI evidence. The status bar identifies the pinned specification even while analysis is pending. Check hover and diagnostics for the result.

## Verification scope

By default each open Zephyr document is a separate compilation. Enable `zephyr.groupByFolder` to check multiple open documents from the same folder together. Leave it off for examples with mutually exclusive revisions. Enable `zephyr.checkIl` to require the [CIL subset](verification.md). Both options restart the server. For local server development, point the machine setting `zephyr.serverPath` at an absolute path to `zephyr.dll` or an executable. Use **Zephyr: Restart Language Server** after changing that binary.

The server works on the editor's buffers. It does not load projects, read other files in the workspace, or execute user code. Framework references and the Zephyr contracts are available. The client can send pinned contracts through explicit review commands. For external references, conditional compilation, project-wide locks and evidence, use the [SDK or CLI](build.md). A clean Problems panel can also mean that analysis is pending or the server could not start. Check the Zephyr output and run an independent verification before merging.

## Other editors

Launch `dotnet /absolute/path/to/zephyr.dll lsp` or `zephyr lsp` using standard input and output. Use LSP framing with UTF-8 JSON and UTF-16 positions. Associate `.zcs` with language ID `zephyr`. The initialization options `groupByFolder` and `checkIl` are booleans and default to `false`.

The server supports full and incremental synchronization, versioned push diagnostics, hover, completion, document symbols and definition requests. Diagnostics include the stable code, a related location when available, and structured witness data. Edits replace pending work and interrupt obsolete checks. Symbols and Zephyr keyword help remain available while a proof is running. The [protocol tests](../tests/Zephyr.IntegrationTests/LanguageServerTests.cs) show an end-to-end session. Unchanged open groups retain their analysis. A single-file edit can reuse the rest of its Roslyn compilation and [eligible proofs](verification.md#incremental-checks-and-evidence).

Clients detecting `capabilities.experimental.zephyrReviewContracts` can call `zephyr/reviewContracts` with an open versioned document and an action.

```json
{
  "textDocument": { "uri": "file:///project/Budget.zcs", "version": 4 },
  "action": "pin"
}
```

* `pin` requires a successful verification of the current group. `load` takes the additional `lockText` field with a reviewed lock as JSON **text**. The server validates the text and schedules a check, even if the candidate is failing. A successful request acknowledges the pin. Verification results arrive via `publishDiagnostics`, including `data.contractChange` for a review mismatch.
* The response contains `scope`, `lockText`, `hash` and `methodCount`. Restore these pins on restart with `initializationOptions.pinnedReviews`, an array of `{ scope, lockText }` pairs. The server limits combined pins to 2 MiB to leave room for framing. The VS Code client also limits a selected JSON file to 2 MiB.
* `clear` releases the pin and returns its scope with null `lockText`. Stale requests, unverified pins and attempts to overwrite existing pins fail. The [review tests](../tests/Zephyr.IntegrationTests/EditorReviewTests.cs) cover the protocol, folder membership and restoration.
