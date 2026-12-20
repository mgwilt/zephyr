using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Zephyr.LanguageServer;

/// <summary>Language Server Protocol over stdio. Only the editor's open buffers are inspected.</summary>
public static class ZephyrLanguageServer
{
    public static async Task<int> RunAsync(Stream input, Stream output, CancellationToken cancellation = default)
    {
        using var protocol = new Protocol(input, output);
        var documents = new Dictionary<string, OpenDocument>(StringComparer.Ordinal);
        var queue = new AnalysisQueue(protocol);
        var reviews = new ReviewRegistry();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Task worker = queue.RunAsync(stop.Token);
        bool initialized = false;
        bool shuttingDown = false;
        bool group = false;
        bool checkIl = false;
        try
        {
            while (true)
            {
                JsonElement? message;
                try
                {
                    message = await protocol.ReadAsync(cancellation);
                }
                catch (JsonException)
                {
                    await Error(null, -32700, "Invalid JSON.");
                    continue;
                }

                if (message == null)
                {
                    return shuttingDown ? 0 : 1;
                }

                JsonElement request = message.Value;
                if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("method", out JsonElement methodElement) ||
                    methodElement.ValueKind != JsonValueKind.String)
                {
                    await Error(null, -32600, "Expected a JSON-RPC request.");
                    continue;
                }

                string method = methodElement.GetString()!;
                bool reply = request.TryGetProperty("id", out JsonElement id);
                request.TryGetProperty("params", out JsonElement parameters);
                if (method == "exit")
                {
                    return shuttingDown ? 0 : 1;
                }

                if ((!initialized && method != "initialize") || shuttingDown || (initialized && method == "initialize"))
                {
                    if (reply)
                    {
                        await Error(id, initialized ? -32600 : -32002, "Invalid language server state.");
                    }

                    continue;
                }

                try
                {
                    object? result = null;
                    switch (method)
                    {
                        case "initialize":
                            if (parameters.ValueKind == JsonValueKind.Object &&
                                parameters.TryGetProperty("initializationOptions", out JsonElement settings) &&
                                settings.ValueKind == JsonValueKind.Object)
                            {
                                group = settings.TryGetProperty("groupByFolder", out JsonElement linked) && linked.ValueKind == JsonValueKind.True;
                                checkIl = settings.TryGetProperty("checkIl", out JsonElement il) && il.ValueKind == JsonValueKind.True;
                                if (settings.TryGetProperty("pinnedReviews", out JsonElement pins))
                                {
                                    reviews.Restore(pins);
                                }
                            }

                            initialized = true;
                            result = new
                            {
                                serverInfo = new { name = "Zephyr", version = typeof(ZephyrLanguageServer).Assembly.GetName().Version!.ToString(3) },
                                capabilities = new
                                {
                                    positionEncoding = "utf-16",
                                    textDocumentSync = new { openClose = true, change = 2 },
                                    completionProvider = new { resolveProvider = false },
                                    documentSymbolProvider = true,
                                    hoverProvider = true,
                                    definitionProvider = true,
                                    experimental = new { zephyrReviewContracts = true }
                                }
                            };
                            break;
                        case "shutdown":
                            shuttingDown = true;
                            await stop.CancelAsync();
                            break;
                        case "textDocument/didOpen":
                        case "textDocument/didChange":
                        case "textDocument/didClose":
                        case "textDocument/hover":
                        case "textDocument/completion":
                        case "textDocument/definition":
                        case "textDocument/documentSymbol":
                        case "zephyr/reviewContracts":
                            JsonElement doc = parameters.GetProperty("textDocument");
                            string uri = doc.GetProperty("uri").GetString() ?? throw new ArgumentException("Expected a document URI.");
                            if (method == "textDocument/didOpen")
                            {
                                documents[uri] = OpenDocument.Create(uri, doc.GetProperty("version").GetInt32(),
                                    doc.GetProperty("text").GetString() ?? throw new ArgumentException("Expected document text."),
                                    doc.TryGetProperty("languageId", out JsonElement language) && language.GetString() == "zephyr");
                                Schedule();
                                break;
                            }

                            if (!documents.TryGetValue(uri, out OpenDocument? open))
                            {
                                throw new ArgumentException("Document is not open.");
                            }

                            if (method == "zephyr/reviewContracts")
                            {
                                if (!reply || doc.GetProperty("version").GetInt32() != open.Version)
                                {
                                    throw new ArgumentException("Review requests require the current open document version.");
                                }

                                result = reviews.Update(open.Scope(group), parameters, queue.GetAnalysis(uri));
                                Schedule();
                            }
                            else if (method == "textDocument/didClose")
                            {
                                documents.Remove(uri);
                                Schedule();
                                await EditorFeatures.PublishAsync(protocol, open, [], cancellation);
                            }
                            else if (method == "textDocument/didChange")
                            {
                                OpenDocument next = open.Change(doc.GetProperty("version").GetInt32(), parameters.GetProperty("contentChanges"));
                                if (next != open)
                                {
                                    documents[uri] = next;
                                    Schedule();
                                }
                            }
                            else
                            {
                                Analysis? analysis = queue.GetAnalysis(uri);
                                result = method switch
                                {
                                    "textDocument/documentSymbol" => EditorFeatures.Symbols(open),
                                    "textDocument/completion" => EditorFeatures.Completions(open, analysis, parameters.GetProperty("position")),
                                    _ => EditorFeatures.AtPosition(open, analysis, parameters.GetProperty("position"),
                                        method == "textDocument/definition")
                                };
                            }

                            break;
                        default:
                            if (reply)
                            {
                                await Error(id, -32601, "Method not found.");
                            }

                            continue;
                    }

                    if (reply)
                    {
                        await protocol.WriteAsync(new { jsonrpc = "2.0", id, result }, cancellation);
                    }
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or KeyNotFoundException or
                    FormatException or JsonException)
                {
                    if (reply)
                    {
                        await Error(id, -32602, error.Message);
                    }
                }
            }
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await worker;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
        }

        void Schedule() => queue.Schedule(documents.Values, group, checkIl, reviews.Reviews);

        Task Error(JsonElement? id, int code, string message) => protocol.WriteAsync(
            new { jsonrpc = "2.0", id, error = new { code, message } }, cancellation);
    }
}
