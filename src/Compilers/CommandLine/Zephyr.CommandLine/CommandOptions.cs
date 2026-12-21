using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using Zephyr.Native;
using Zephyr.Verification;

namespace Zephyr.CommandLine;

internal sealed record CommandOptions
{
    public string Command { get; private init; } = "verify";
    public string? ReviewKind { get; private set; }
    public string[] Inputs { get; private init; } = [];
    public string Format { get; private set; } = "text";
    public string? Output { get; private set; }
    public string? Lock { get; private set; }
    public string? Report { get; private set; }
    public string? Evidence { get; private set; }
    public string? Certificate { get; private set; }
    public string? Binary { get; private set; }
    public string? Bindings { get; private set; }
    public NativeTarget? Target { get; private set; }
    public string? BuildRequest { get; private set; }
    public int Timeout { get; private set; } = 5_000;
    public int MaxPaths { get; private set; } = 256;
    public int Jobs { get; private set; } = VerificationOptions.DefaultParallelism;
    public bool All { get; private set; }
    public bool CheckIl { get; private set; }
    public bool Export { get; private set; }
    public string? ExportPath => Export ? (Output ?? Binary!) + LibraryBundle.Extension : null;
    public List<string> Libraries { get; } = [];
    public ImmutableArray<LibraryInput> LibraryInputs { get; private init; } = [];
    public bool Force { get; private set; }
    public bool Executable { get; private set; }
    public bool NativeExecutable => Target != null && Executable;
    public bool WritesAssembly => Command == "build" ||
        Command is "watch" or "compare" or "refine" && Output != null && Target == null;
    public bool WritesNative => Command == "native" || Command == "watch" && Output != null && Target != null;
    public bool CheckedArithmetic { get; private set; }
    public bool Verbose { get; private set; }
    public List<string> Defines { get; } = [];

    public CommandOptions ForInput(string input) => this with { Inputs = [input] };

    public CommandOptions WithLibraries(ImmutableArray<LibraryInput> libraries) =>
        this with { LibraryInputs = libraries, CheckIl = CheckIl || !libraries.IsEmpty };

    public static CommandOptions Parse(string[] args)
    {
        if (args is [] or ["-h" or "--help" or "help"])
        {
            return new CommandOptions { Command = "help" };
        }

        if (args is ["--version" or "version"])
        {
            return new CommandOptions { Command = "version" };
        }

        if (args[0] is not ("verify" or "build" or "native" or "lock" or "lower" or "watch" or "replay" or "explain" or "compare" or "refine"))
        {
            throw new ArgumentException($"Unknown command '{args[0]}'. See zephyr --help.");
        }

        var inputs = new List<string>();
        if (args is [_, "-h" or "--help"])
        {
            return new CommandOptions { Command = "help" };
        }

        var result = new CommandOptions
        {
            Command = args[0],
            ReviewKind = args[0] is "compare" or "refine" ? args[0] : null
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 1; i < args.Length; i++)
        {
            string option = args[i];
            if (option == "--")
            {
                inputs.AddRange(args[(i + 1)..]);
                break;
            }

            if (option.StartsWith('-'))
            {
                string key = option switch
                {
                    "-o" => "--output",
                    "-v" => "--verbose",
                    "--json" => "--format",
                    _ => option
                };
                if (!seen.Add(key) && key is not ("--define" or "--library"))
                {
                    throw new ArgumentException($"Specify {key} only once.");
                }

                if (result.Command == "explain" ||
                    result.Command == "lower" && key is not ("--output" or "--define" or "--build-request"))
                {
                    throw new ArgumentException($"{option} is not supported by {result.Command}.");
                }
            }

            string Next()
            {
                if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith('-'))
                {
                    throw new ArgumentException($"Missing value for {option}.");
                }

                return args[i];
            }

            int Number() => int.TryParse(Next(), NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value > 0
                ? value : throw new ArgumentException($"{option} requires a positive integer.");

            switch (option)
            {
                case "--compare" or "--refine":
                    if (result.Command != "replay" || result.ReviewKind != null)
                    {
                        throw new ArgumentException("Use exactly one of --compare or --refine when replaying a review.");
                    }

                    result.ReviewKind = option[2..];
                    break;
                case "--format": result.Format = Next(); break;
                case "--json": result.Format = "json"; break;
                case "-o" or "--output": result.Output = Next(); break;
                case "--lock": result.Lock = Next(); break;
                case "--report": result.Report = Next(); break;
                case "--evidence": result.Evidence = Next(); break;
                case "--certificate": result.Certificate = Next(); break;
                case "--binary": result.Binary = Next(); break;
                case "--library": result.Libraries.Add(Next()); break;
                case "--export": result.Export = true; break;
                case "--bindings": result.Bindings = Next(); break;
                case "--target": result.Target = NativeTargets.Parse(Next()); break;
                case "--build-request": result.BuildRequest = Next(); break;
                case "--timeout": result.Timeout = Number(); break;
                case "--max-paths": result.MaxPaths = Number(); break;
                case "--jobs": result.Jobs = Number(); break;
                case "--define": result.Defines.Add(Next()); break;
                case "--all": result.All = true; break;
                case "--il": result.CheckIl = true; break;
                case "--force": result.Force = true; break;
                case "--exe": result.Executable = true; break;
                case "--checked": result.CheckedArithmetic = true; break;
                case "-v" or "--verbose": result.Verbose = true; break;
                default:
                    if (option.StartsWith('-'))
                    {
                        throw new ArgumentException($"Unknown option '{option}'.");
                    }

                    inputs.Add(option);
                    break;
            }
        }

        if (result.Format is not ("text" or "json" or "agent" or "sarif"))
        {
            throw new ArgumentException("Choose text, json, agent or sarif for --format.");
        }

        if (result.Certificate != null)
        {
            if (result.Evidence == null || result.Command is not ("verify" or "build" or "native" or "watch" or "replay" or "compare" or "refine"))
            {
                throw new ArgumentException("Use --certificate with --evidence on verify, build, native, watch, compare, refine or replay.");
            }

            result.CheckIl |= result.WritesAssembly || result.Binary != null;
        }

        if (result.ReviewKind != null)
        {
            if (inputs.Count != 2 || result.BuildRequest != null || result.Target != null)
            {
                throw new ArgumentException($"{result.ReviewKind} expects a reference and a candidate as two managed source inputs.");
            }

            result.CheckIl |= result.ReviewKind == "compare" || result.Output != null || result.Binary != null;
        }

        if (result.BuildRequest != null && (result.Command is not ("verify" or "lower" or "replay") ||
            result.Command == "lower" && result.Output == null))
        {
            throw new ArgumentException("Use --build-request with verify, replay or lower -o.");
        }

        if (result.BuildRequest != null && (result.Executable || result.CheckedArithmetic || result.Defines.Count != 0))
        {
            throw new ArgumentException("An MSBuild request already specifies output kind, checked arithmetic and defines.");
        }

        if (result.Command == "native")
        {
            result.Target ??= OperatingSystem.IsMacOS() ? NativeTarget.MacOSArm64 :
                OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64
                    ? NativeTarget.LinuxX64 : NativeTarget.LinuxArm64;
        }

        if (result.Target != null)
        {
            if (result.Command is not ("native" or "verify" or "replay" or "watch") || result.BuildRequest != null)
            {
                throw new ArgumentException("Use --target with native, verify, watch or replay on source files.");
            }

            if (result.NativeExecutable)
            {
                if (result.Target == NativeTarget.MacOSArm64 || result.Bindings != null)
                {
                    throw new ArgumentException("Use --exe with --target linux-x64 or linux-arm64 and no --bindings.");
                }

                result.All = true;
            }

            result.CheckIl = true;
        }

        if (result.Export && (result.Executable || result.Target != null ||
            !result.WritesAssembly && !(result.Command == "verify" &&
                result.Binary?.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) == true)))
        {
            throw new ArgumentException("Use --export with a managed library build or verify --binary FILE.dll.");
        }

        if (result.Libraries.Count != 0 && result.Target != null)
        {
            throw new ArgumentException("Use --library with managed verify, build, watch, lock, compare, refine or replay.");
        }

        if (result.Libraries.Any(path => !path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("--library requires an implementation DLL.");
        }

        result.CheckIl |= result.Export || result.Libraries.Count != 0 || result.Command == "watch" && result.Output != null;
        if (result.Command is "build" or "native" or "lock" && result.Output == null)
        {
            throw new ArgumentException("Specify the destination with --output.");
        }

        if (result.Bindings != null && (result.Target == null || result.Command != "native" && result.Binary == null ||
            !result.Bindings.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("Use --bindings NAME.g.cs with native, or with --binary and --target to check a generated file.");
        }

        if (result.Output != null && result.Command is not ("build" or "native" or "lock" or "lower" or "watch" or "compare" or "refine") ||
            result.Force && result.Command != "lock" || result.Lock != null && result.Command == "lock")
        {
            throw new ArgumentException("This command does not support the requested output or lock options.");
        }

        if (result.Command is "explain" or "lower" && inputs.Count != 1 && result.BuildRequest == null)
        {
            throw new ArgumentException($"{result.Command} expects exactly one argument.");
        }

        if (result.Command == "replay" && result.Evidence == null || result.Binary != null &&
            result.Command != "replay" && !(result.Command == "verify" && result.CheckIl))
        {
            throw new ArgumentException("Use --binary with verify --il or replay. Replay requires --evidence.");
        }

        if ((inputs.Count == 0) == (result.BuildRequest == null))
        {
            throw new ArgumentException("Specify input files, a source folder, or an MSBuild request.");
        }

        return result with { Inputs = inputs.ToArray() };
    }
}
