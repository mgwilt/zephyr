using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Zephyr.CSharp;
using Zephyr.Verification;

namespace Zephyr.LanguageServer;

internal sealed record DocumentGroup(string Scope, ImmutableArray<OpenDocument> Documents, bool CheckIl, Review? Review);
internal sealed record Analysis(DocumentGroup Group, ZephyrCompilation Compilation, VerificationResult Result);

/// <summary>One active verifier and at most one replacement snapshot. Stale results are discarded.</summary>
internal sealed class AnalysisQueue(Protocol protocol)
{
    private sealed record Snapshot(long Revision, DocumentGroup[] Groups);

    private sealed class GroupSession
    {
        private ZephyrCompilation? _compilation;
        public VerificationSession Verifier { get; } = new();

        public ZephyrCompilation Update(ImmutableArray<OpenDocument> documents)
        {
            // Keep the generator driver and the unchanged Roslyn trees on a
            // single-buffer edit. Additions and removals require a new input.
            if (_compilation != null)
            {
                SourceDocument[] before = _compilation.Inputs.ToArray();
                if (before.Length == documents.Length)
                {
                    int changed = -1;
                    for (int i = 0; i < before.Length; i++)
                    {
                        if (before[i] != documents[i].Source)
                        {
                            if (changed >= 0 || before[i].Path != documents[i].Uri)
                            {
                                return Rebuild();
                            }

                            changed = i;
                        }
                    }

                    if (changed >= 0)
                    {
                        _compilation = _compilation.Replace(before[changed], documents[changed].Source);
                    }

                    return _compilation;
                }
            }

            return Rebuild();

            ZephyrCompilation Rebuild() => _compilation = ZephyrCompilation.Create(documents.Select(doc => doc.Source));
        }
    }

    private readonly Channel<Snapshot> _edits = Channel.CreateBounded<Snapshot>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly Lock _gate = new();
    private readonly Dictionary<string, GroupSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Analysis> _current = new(StringComparer.Ordinal);
    private CancellationTokenSource? _active;
    private long _revision;

    public Analysis? GetAnalysis(string uri)
    {
        lock (_gate)
        {
            return _current.GetValueOrDefault(uri);
        }
    }

    public void Schedule(IEnumerable<OpenDocument> documents, bool groupByFolder, bool checkIl,
        IReadOnlyDictionary<string, Review> reviews)
    {
        DocumentGroup[] groups = documents.GroupBy(doc => doc.Scope(groupByFolder), StringComparer.Ordinal)
            .Select(group => new DocumentGroup(group.Key, group.OrderBy(doc => doc.Uri, StringComparer.Ordinal)
                .ToImmutableArray(), checkIl, reviews.GetValueOrDefault(group.Key))).ToArray();
        lock (_gate)
        {
            _active?.Cancel();
            var keep = new HashSet<string>(StringComparer.Ordinal);
            foreach (DocumentGroup group in groups)
            {
                if (_current.TryGetValue(group.Documents[0].Uri, out Analysis? cached) &&
                    cached.Group.CheckIl == group.CheckIl && cached.Group.Review == group.Review &&
                    cached.Group.Documents.SequenceEqual(group.Documents) &&
                    group.Documents.All(d => ReferenceEquals(_current.GetValueOrDefault(d.Uri), cached)))
                {
                    keep.UnionWith(group.Documents.Select(doc => doc.Uri));
                }
            }

            foreach (string uri in _current.Keys.Except(keep, StringComparer.Ordinal).ToArray())
            {
                _current.Remove(uri);
            }

            _edits.Writer.TryWrite(new Snapshot(++_revision, groups));
        }
    }

    public async Task RunAsync(CancellationToken cancellation)
    {
        await foreach (Snapshot edit in _edits.Reader.ReadAllAsync(cancellation))
        {
            using var next = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            lock (_gate)
            {
                if (edit.Revision != _revision)
                {
                    continue;
                }

                _active = next;
            }

            try
            {
                await Task.Delay(150, next.Token);
                await CheckAsync(edit, next.Token);
            }
            catch (OperationCanceledException) when (next.IsCancellationRequested)
            {
                // The next snapshot is already queued, or the editor is closing.
            }
            catch (Microsoft.Z3.Z3Exception) when (next.IsCancellationRequested)
            {
                // The native solver can report an interrupt before the token is observed.
            }
            finally
            {
                lock (_gate)
                {
                    _active = null;
                }
            }
        }
    }

    private async Task CheckAsync(Snapshot edit, CancellationToken token)
    {
        foreach (string key in _sessions.Keys.Except(edit.Groups.Select(group => group.Scope), StringComparer.Ordinal).ToArray())
        {
            _sessions.Remove(key);
        }

        foreach (DocumentGroup group in edit.Groups)
        {
            token.ThrowIfCancellationRequested();
            if (GetAnalysis(group.Documents[0].Uri) != null)
            {
                continue;
            }

            if (!_sessions.TryGetValue(group.Scope, out GroupSession? session))
            {
                _sessions.Add(group.Scope, session = new GroupSession());
            }

            ZephyrCompilation input = session.Update(group.Documents);
            VerificationResult result;
            try
            {
                result = session.Verifier.Verify(input, new VerificationOptions { CheckIntermediateLanguage = group.CheckIl },
                    group.Review?.Contract, token);
            }
            catch (Exception exception) when (!token.IsCancellationRequested &&
                exception is ArgumentException or InvalidOperationException or Microsoft.Z3.Z3Exception or DllNotFoundException)
            {
                result = new VerificationResult([], [new VerificationDiagnostic("ZPH1005",
                    $"Verification could not complete. {exception.Message}", SourceLocation.None)]);
            }

            var analysis = new Analysis(group, input, result);
            foreach (OpenDocument document in group.Documents)
            {
                // Commit under the writer lock. The client may send its next
                // edit before FlushAsync returns. Groups become reusable only
                // when every document has started its non-cancellable frame.
                await EditorFeatures.PublishAsync(protocol, document, result.Diagnostics, token, () =>
                {
                    lock (_gate)
                    {
                        token.ThrowIfCancellationRequested();
                        _current[document.Uri] = analysis;
                    }
                });
            }
        }
    }
}
