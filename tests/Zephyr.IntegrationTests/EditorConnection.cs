using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Zephyr.LanguageServer;

namespace Zephyr.IntegrationTests;

/// <summary>Run the actual stdio transport. Unexpected notifications fail the next request.</summary>
internal sealed class EditorConnection : IDisposable
{
    private readonly Process _process = Process.Start(new ProcessStartInfo("dotnet")
    {
        ArgumentList = { typeof(CommandLine.Program).Assembly.Location, "lsp" },
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        UseShellExecute = false
    })!;
    private readonly Protocol _client;
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(60));
    private int _id;

    public EditorConnection()
    {
        _client = new Protocol(_process.StandardOutput.BaseStream, _process.StandardInput.BaseStream);
    }

    public async Task Initialize(object? initializationOptions = null)
    {
        JsonElement init = await Request("initialize", new { capabilities = new { }, initializationOptions });
        JsonElement capabilities = init.GetProperty("capabilities");
        Assert.Equal("utf-16", capabilities.GetProperty("positionEncoding").GetString());
        Assert.True(capabilities.GetProperty("experimental").GetProperty("zephyrReviewContracts").GetBoolean());
        await Notify("initialized", new { });
    }

    public Task Notify(string method, object parameters) =>
        _client.WriteAsync(new { jsonrpc = "2.0", method, @params = parameters }, _timeout.Token);

    public async Task<JsonElement> Read() =>
        await _client.ReadAsync(_timeout.Token) ?? throw new EndOfStreamException();

    public async Task<JsonElement> Request(string method, object? parameters, bool expectError = false)
    {
        int id = ++_id;
        await _client.WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, _timeout.Token);
        JsonElement response = await Read();
        Assert.True(response.TryGetProperty("id", out JsonElement reply) && reply.GetInt32() == id, response.GetRawText());
        Assert.True(expectError == response.TryGetProperty("error", out _), response.GetRawText());
        return response.GetProperty(expectError ? "error" : "result");
    }

    public Task Open(string uri, string text) => Notify("textDocument/didOpen",
        new { textDocument = new { uri, version = 1, languageId = "zephyr", text } });

    public Task Edit(string uri, int version, string text) => Notify("textDocument/didChange",
        new { textDocument = new { uri, version }, contentChanges = new[] { new { text } } });

    public Task<JsonElement> Review(string uri, int version, string action, string? lockText = null, bool expectError = false) =>
        Request("zephyr/reviewContracts", new { textDocument = new { uri, version }, action, lockText }, expectError);

    public async Task<JsonElement> Diagnostics(string uri, int version)
    {
        JsonElement message = await Read();
        Assert.Equal("textDocument/publishDiagnostics", message.GetProperty("method").GetString());
        JsonElement parameters = message.GetProperty("params");
        Assert.Equal(uri, parameters.GetProperty("uri").GetString());
        Assert.Equal(version, parameters.GetProperty("version").GetInt32());
        return parameters.GetProperty("diagnostics");
    }

    public async Task<string> Hover(string uri, int character)
    {
        JsonElement result = await Request("textDocument/hover",
            new { textDocument = new { uri }, position = new { line = 0, character } });
        return result.GetProperty("contents").GetProperty("value").GetString()!;
    }

    public async Task Shutdown()
    {
        Assert.Equal(JsonValueKind.Null, (await Request("shutdown", null)).ValueKind);
        await Notify("exit", new { });
        await _process.WaitForExitAsync(_timeout.Token);
        Assert.Equal(0, _process.ExitCode);
    }

    public void Dispose()
    {
        if (!_process.HasExited)
        {
            _process.Kill();
        }

        _client.Dispose();
        _process.Dispose();
        _timeout.Dispose();
    }
}
