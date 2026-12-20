using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Zephyr.CommandLine;

/// <summary>
/// Notifications reduce latency. A periodic rescan remains authoritative
/// for dropped events, missing directories and filesystems without watchers.
/// </summary>
internal sealed class WatchChanges : IDisposable
{
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly HashSet<string> _files = new(Inputs.OutputComparer);
    private int _rescanMilliseconds = 250;
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite
    });

    public WatchChanges(CommandOptions options, Inputs inputs)
    {
        var roots = new Dictionary<string, bool>(Inputs.OutputComparer);
        foreach (string path in options.Inputs.Concat(inputs.ExternalFiles).Concat(options.Lock is { } file ? [file] : []))
        {
            string full = Path.GetFullPath(path);
            if (Directory.Exists(full))
            {
                roots[full] = true;
            }
            else
            {
                _files.Add(full);
                if (Path.GetDirectoryName(full) is { } parent)
                {
                    roots.TryAdd(parent, false);
                }
            }
        }

        foreach ((string directory, bool recursive) in roots)
        {
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(directory)
                {
                    IncludeSubdirectories = recursive,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                watcher.Created += OnChange;
                watcher.Changed += OnChange;
                watcher.Deleted += OnChange;
                watcher.Renamed += OnChange;
                watcher.Error += OnError;
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or
                UnauthorizedAccessException or PlatformNotSupportedException)
            {
                watcher?.Dispose();
            }
        }
    }

    private void OnError(object sender, ErrorEventArgs args) => _signal.Writer.TryWrite(true);

    private void OnChange(object sender, FileSystemEventArgs args)
    {
        if (Relevant(args.FullPath) || args is RenamedEventArgs renamed && Relevant(renamed.OldFullPath))
        {
            _signal.Writer.TryWrite(true);
        }
    }

    private bool Relevant(string path) => _files.Contains(path) || path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".zcs", StringComparison.OrdinalIgnoreCase);

    private int IdleInterval => _watchers.Count == 0 ? 250 : 1000;

    // A filesystem can accept a watcher yet never deliver notifications.
    // Check again soon after a real edit, backing off on unchanged input.
    // Factor in the measured cost of rereading large trees or references.
    public void AfterEdit(TimeSpan rescan) =>
        _rescanMilliseconds = (int)Math.Clamp(Math.Ceiling(rescan.TotalMilliseconds * 20), 15, IdleInterval);

    public async Task WaitAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(_rescanMilliseconds);
        _rescanMilliseconds = Math.Min(IdleInterval, _rescanMilliseconds * 2);
        try
        {
            await _signal.Reader.ReadAsync(timeout.Token);
            // Coalesce adjacent notifications from a single editor save.
            await Task.Delay(10, token);
            _signal.Reader.TryRead(out _);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // Rescan all contents on the periodic tick.
        }
    }

    public void Dispose()
    {
        foreach (FileSystemWatcher watcher in _watchers)
        {
            watcher.Dispose();
        }

        _signal.Writer.TryComplete();
    }
}
