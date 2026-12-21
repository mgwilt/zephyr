namespace Zephyr.CommandLine;

internal static class Help
{
    public const string Text = """
        Zephyr  |  contract verification for C#

        zephyr verify FILE...                 Verify .cs and .zcs files or a source folder
        zephyr compare BEFORE AFTER           Compare return values and memory effects
        zephyr refine BEFORE AFTER            Prove the candidate preserves reviewed promises
        zephyr build FILE... -o NAME.dll      Verify and emit a .NET library
        zephyr native FILE... -o NAME.o       Verify and emit a native object and C header
        zephyr native FILE --exe -o NAME.elf  Emit a standalone Linux command with --target
        zephyr lock FILE... -o LOCK.json      Record reviewed signatures, effects and contracts
        zephyr replay FILE... --evidence E    Regenerate and replay recorded obligations
        zephyr replay --compare BEFORE AFTER --evidence E
        zephyr replay --refine BEFORE AFTER --evidence E
        zephyr watch FILE... [-o OUTPUT]      Recheck edits and optionally emit verified builds
        zephyr lsp                            Run the language server on stdio
        zephyr lower INPUT.zcs [-o OUT.cs]    Inspect generated C# without verifying
        zephyr explain CODE                   Describe a diagnostic

        --format text|json|agent|sarif
                                     Use agent for compact JSON with witnesses (default text)
        --json                       Shorthand for --format json
        --report FILE                Also save the full JSON report, including all obligations
        --lock FILE                  Require the reviewed surface (on BEFORE for refine)
        -o NAME.dll                  With compare or refine, check and emit the candidate DLL
        --evidence FILE              Save solver inputs and input hashes on success
        --certificate FILE           Require a checked bit-vector proof for every query in --evidence
        --binary FILE                Check a trusted build's CIL, a native file or the reviewed DLL on replay
        --il                         Also prove supported CIL agrees with C#
        --export                     Save library sources beside the DLL as .dll.zephyr.json
        --library FILE.dll           Recheck a dependency and import its contracts (repeatable)
        --target RID                 Check osx-arm64, linux-arm64 or linux-x64 (implies --il)
        --bindings NAME.g.cs         Generate or check guarded C# bindings for a native object
        --all                        Require [Verified] on all method declarations
        --define NAME                Define a conditional compilation symbol (repeatable)
        --checked                    Enable overflow checking by default
        --exe                        Compile a managed console or a Linux native entry point
        --timeout N                  Solver limit in milliseconds per obligation (5000)
        --max-paths N                Symbolic branch budget per method (256)
        --jobs N                     Concurrent methods or replay queries (default up to 4, 1 for serial)
        --force                      Allow replacing an existing contract lock
        -v, --verbose                Print per-method results
        --version                    Print the tool version

        Exit codes  0 success   1 verification failed   2 invalid input or tool error   130 canceled
        """;
}
