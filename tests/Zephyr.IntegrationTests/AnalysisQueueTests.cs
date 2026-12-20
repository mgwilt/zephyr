using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Zephyr.LanguageServer;

namespace Zephyr.IntegrationTests;

public sealed class AnalysisQueueTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientCanEditDuringTheFinalFlushOfADiagnosticsGroup(bool changeOriginal)
    {
        const string Text = "static class A { static verified int Identity(int n) ensures result == n; => n; }";
        var first = OpenDocument.Create("file:///policy/A.zcs", 1, Text, isZephyr: true);
        var next = changeOriginal ?
            OpenDocument.Create(first.Uri, 2, Text.Replace("=> n;", "=> n + 1;"), isZephyr: true) :
            OpenDocument.Create("file:///policy/B.zcs", 1, Text, isZephyr: true);
        using var output = new ClientStream();
        using var server = new Protocol(Stream.Null, output);
        var queue = new AnalysisQueue(server);
        var reviews = new Dictionary<string, Review>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        output.OnFlush = count =>
        {
            // The client sees the full frame before the writer resumes.
            if (count == 1)
            {
                queue.Schedule(changeOriginal ? [next] : [first, next], false, false, reviews);
            }
            else
            {
                received.TrySetResult();
            }
        };

        Task worker = queue.RunAsync(stop.Token);
        try
        {
            queue.Schedule([first], false, false, reviews);
            await received.Task.WaitAsync(timeout.Token);
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
        }

        output.Position = 0;
        using var client = new Protocol(output, Stream.Null);
        await Expect(first, error: false);
        await Expect(next, error: changeOriginal);
        Assert.Null(await client.ReadAsync(timeout.Token));

        async Task Expect(OpenDocument document, bool error)
        {
            JsonElement frame = (await client.ReadAsync(timeout.Token))!.Value.GetProperty("params");
            Assert.Equal(document.Uri, frame.GetProperty("uri").GetString());
            Assert.Equal(document.Version, frame.GetProperty("version").GetInt32());
            Assert.Equal(error, frame.GetProperty("diagnostics").GetArrayLength() > 0);
        }
    }

    private sealed class ClientStream : MemoryStream
    {
        private int _frames;
        public Action<int>? OnFlush { get; set; }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            OnFlush?.Invoke(++_frames);
            return Task.CompletedTask;
        }
    }
}
