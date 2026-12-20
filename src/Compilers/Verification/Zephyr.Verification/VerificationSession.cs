using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using Zephyr.CSharp;
using Zephyr.Native;

namespace Zephyr.Verification;

/// <summary>
/// A single editor or watch session. Holds successful source, managed and
/// native library proofs for the last snapshot in memory. Linux applications,
/// external binaries, library graphs and evidence never use these cached proofs.
/// </summary>
public sealed class VerificationSession
{
    private readonly Lock _gate = new();
    private Snapshot? _last;

    public VerificationResult Verify(ZephyrCompilation input, VerificationOptions? options = null,
        CancellationToken cancellationToken = default) => Verify(input, options, null, cancellationToken);

    /// <summary>Enforce a review lock on every result, including cache hits.
    /// A rejected specification cannot displace the previous accepted snapshot.</summary>
    public VerificationResult Verify(ZephyrCompilation input, VerificationOptions? options, ContractLock? reviewedLock,
        CancellationToken cancellationToken = default)
    {
        VerificationResult Review(VerificationResult result) => reviewedLock?.Enforce(result) ?? result;

        options ??= new VerificationOptions();
        if (!input.Libraries.IsEmpty || options.IncludeQueries || options.NativeExecutable)
        {
            return Review(new ZephyrVerifier().Verify(input, options, cancellationToken));
        }

        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_last?.TryReuse(input, options) is { } unchanged)
            {
                return Review(unchanged);
            }

            var next = new Snapshot(input, options);
            VerificationResult result = Review(ZephyrVerifier.VerifyCore(input, options, [], cancellationToken, next, _last));
            if (result.Success)
            {
                next.Remember(result);
                _last = next;
            }

            return result;
        }
    }

    internal sealed class Snapshot(ZephyrCompilation input, VerificationOptions options)
    {
        private readonly ZephyrCompilation _input = input;
        private readonly VerificationOptions _options = options;
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _keys = new(StringComparer.Ordinal);
        private readonly Dictionary<MethodContract, LocalInput?> _inputs = [];
        private readonly Dictionary<string, NativeFunction> _functions = new(StringComparer.Ordinal);
        private string? _environment;
        private VerificationResult? _reused;

        private sealed record LocalInput(string Key, HashSet<MethodContract> Callees);
        internal sealed record Entry(string Key, MethodVerification Method, NativeFunction? Function);

        // Both the Roslyn compilation and the options are immutable. No symbols
        // or source locations need re-binding for the identical snapshot.
        internal VerificationResult? TryReuse(ZephyrCompilation input, VerificationOptions options) =>
            ReferenceEquals(input, _input) && options == _options ? _reused : null;

        internal void Initialize(IEnumerable<MethodContract> methods, CancellationToken cancellation)
        {
            // A change outside a verified body may change binding anywhere, even
            // without any edits to the caller (e.g. new overloads and global usings).
            // Preserve declarations, attributes, directives and all generated code.
            var spans = methods.ToLookup(m => m.Declaration.SyntaxTree, m =>
                m.Declaration.Body?.Span ?? m.Declaration.ExpressionBody?.Span ?? default);
            var environment = new StringBuilder();
            Add(environment, _input.Compilation.AssemblyName!);
            foreach (SyntaxTree tree in _input.Compilation.SyntaxTrees)
            {
                cancellation.ThrowIfCancellationRequested();
                Add(environment, tree.FilePath);
                SourceText text = tree.GetText(cancellation);
                int start = 0;
                foreach (TextSpan span in spans[tree].Where(s => !s.IsEmpty).OrderBy(s => s.Start))
                {
                    Add(environment, text.ToString(TextSpan.FromBounds(start, span.Start)));
                    start = span.End;
                }

                Add(environment, text.ToString(TextSpan.FromBounds(start, text.Length)));
                if (tree.GetRoot(cancellation).ContainsDirectives)
                {
                    // Conditional compilation can cross a body boundary.
                    Add(environment, text.ToString());
                }
            }

            _environment = MethodContract.HashText(environment.ToString());
        }

        internal bool CanReuse(Snapshot? previous) =>
            previous != null && _environment == previous._environment && _options == previous._options &&
            _input.Compilation.Options.Equals(previous._input.Compilation.Options) &&
            _input.Compilation.References.SequenceEqual(previous._input.Compilation.References) &&
            _input.Compilation.SyntaxTrees.Select(t => t.Options)
                .SequenceEqual(previous._input.Compilation.SyntaxTrees.Select(t => t.Options));

        private LocalInput? GetInput(MethodContract method, IReadOnlyDictionary<IMethodSymbol, MethodContract> contracts,
            CilImage? image, CancellationToken cancellation)
        {
            if (_inputs.TryGetValue(method, out LocalInput? known))
            {
                return known;
            }

            var callees = new HashSet<MethodContract>();
            var key = new StringBuilder();
            if (image != null && !method.IsLemma)
            {
                if (image.ProofKey(method, cancellation, callees) is not { } proofKey)
                {
                    _inputs.Add(method, null);
                    return null;
                }

                Add(key, proofKey);
            }

            Add(key, method.Hash);
            AddLocations(method.Models);
            Add(key, method.Declaration.ToString());
            Add(key, _input.OriginalText(method.Declaration));
            SourceLocation location = _input.Map(method.Location);
            Add(key, location.Path);
            Add(key, location.Column.ToString(CultureInfo.InvariantCulture));
            var dependencies = new HashSet<string>(StringComparer.Ordinal);
            if (method.Model.GetOperation(method.Declaration, cancellation) is { } body)
            {
                foreach (IOperation operation in body.DescendantsAndSelf())
                {
                    Add(key, MethodContract.SemanticIdentity(operation));
                    if (operation is IInvocationOperation call && contracts.TryGetValue(call.TargetMethod, out MethodContract? callee) &&
                        dependencies.Add(callee.Name))
                    {
                        callees.Add(callee);
                        Add(key, callee.Hash);
                        AddLocations(callee.Models);
                        if (callee.IsModel)
                        {
                            AddLocations([callee]);
                        }

                        foreach (Clause clause in callee.Clauses)
                        {
                            Add(key, _input.Map(clause.Location).ToString());
                            Add(key, _input.OriginalText(clause.Call.Syntax));
                        }
                    }
                }
            }

            var input = new LocalInput(MethodContract.HashText(key.ToString()), callees);
            _inputs.Add(method, input);
            return input;

            void AddLocations(IEnumerable<MethodContract> models)
            {
                foreach (MethodContract model in models)
                {
                    Add(key, _input.Map(model.Declaration.GetLocation()).ToString());
                    Add(key, _input.OriginalText(model.Declaration));
                }
            }
        }

        internal Entry? Lookup(MethodContract method, IReadOnlyDictionary<IMethodSymbol, MethodContract> contracts,
            CilImage? image, Snapshot? previous, CancellationToken cancellation)
        {
            if (GetInput(method, contracts, image, cancellation) is not { } local)
            {
                return null;
            }

            string hash = local.Key;
            if (_options.NativeTarget != null && !method.IsLemma && local.Callees.Count != 0)
            {
                // Native instructions embed their callees, including calls
                // below another inlined helper. Walk both the bound source
                // and CIL graph. A contract hash alone would miss body edits.
                var seen = new HashSet<MethodContract> { method };
                var pending = new Stack<MethodContract>(local.Callees);
                while (pending.TryPop(out MethodContract? next))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (next.IsLemma || !seen.Add(next))
                    {
                        continue;
                    }

                    if (GetInput(next, contracts, image, cancellation) is not { } dependency)
                    {
                        return null;
                    }

                    foreach (MethodContract child in dependency.Callees)
                    {
                        pending.Push(child);
                    }
                }

                var native = new StringBuilder(local.Key);
                seen.Remove(method);
                foreach (MethodContract dependency in seen.OrderBy(m => m.Name, StringComparer.Ordinal))
                {
                    Add(native, dependency.Name);
                    Add(native, _inputs[dependency]!.Key);
                    Add(native, _input.Map(dependency.Location).ToString());
                }

                hash = MethodContract.HashText(native.ToString());
            }

            _keys.Add(method.Name, hash);
            if (previous == null || !previous._entries.TryGetValue(method.Name, out Entry? entry) || entry.Key != hash ||
                _options.NativeTarget != null && !method.IsLemma && entry.Function == null)
            {
                return null;
            }

            MethodVerification saved = entry.Method;
            SourceLocation location = _input.Map(method.Location);
            int delta = location.Line - saved.Location.Line;
            ImmutableArray<ProofObligation> obligations = saved.Obligations;
            if (delta != 0)
            {
                // Relocate only local spans. Proofs may also point into a callee's
                // specification, in which case prefer a fresh proof to stale positions.
                SourceLocation extent = _input.Map(method.Declaration.GetLocation());
                if (obligations.Any(o => o.Location.Path != location.Path ||
                    o.Location.Line + delta < extent.Line || o.Location.EndLine + delta > extent.EndLine))
                {
                    return null;
                }

                obligations = obligations.Select(o => o with
                {
                    Location = o.Location with { Line = o.Location.Line + delta, EndLine = o.Location.EndLine + delta }
                }).ToImmutableArray();
            }

            return entry with { Method = saved with { Location = location, Reused = true, Obligations = obligations } };
        }

        internal void RecordFunction(string method, NativeFunction function) => _functions.Add(method, function);

        internal void Remember(VerificationResult result)
        {
            _reused = result with { Methods = result.Methods.Select(m => m with { Reused = true }).ToImmutableArray() };
            foreach (MethodVerification method in result.Methods)
            {
                if (_keys.TryGetValue(method.Method, out string? key))
                {
                    _entries.Add(method.Method, new Entry(key, method, _functions.GetValueOrDefault(method.Method)));
                }
            }

            _inputs.Clear();
            _functions.Clear();
            _keys.Clear();
        }

        private static void Add(StringBuilder builder, string part) =>
            builder.Append(part.Length).Append(':').Append(part);
    }
}
