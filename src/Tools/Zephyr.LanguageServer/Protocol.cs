using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Zephyr.LanguageServer;

/// <summary>Content-Length framed JSON-RPC. Header lengths count UTF-8 bytes.</summary>
internal sealed class Protocol(Stream input, Stream output) : IDisposable
{
    private readonly BufferedStream _input = new(input, 8192);
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly byte[] _header = new byte[8192];

    public async ValueTask<JsonElement?> ReadAsync(CancellationToken cancellation)
    {
        int count = 0;
        while (count < _header.Length)
        {
            if (await _input.ReadAsync(_header.AsMemory(count, 1), cancellation) == 0)
            {
                if (count == 0)
                {
                    return null;
                }

                throw new EndOfStreamException("Unexpected EOF in the LSP header.");
            }

            count++;
            if (count < 4 || !_header.AsSpan(count - 4, 4).SequenceEqual("\r\n\r\n"u8))
            {
                continue;
            }

            const string Name = "Content-Length:";
            int length = -1;
            foreach (string line in Encoding.ASCII.GetString(_header, 0, count).Split("\r\n"))
            {
                if (line.StartsWith(Name, StringComparison.OrdinalIgnoreCase))
                {
                    if (length != -1 || !int.TryParse(line.AsSpan(Name.Length).Trim(), NumberStyles.None,
                        CultureInfo.InvariantCulture, out length))
                    {
                        throw new InvalidDataException("Invalid LSP Content-Length.");
                    }
                }
            }

            if (length is < 1 or > 16 * 1024 * 1024)
            {
                throw new InvalidDataException("Missing or excessive LSP Content-Length.");
            }

            byte[] body = new byte[length];
            await _input.ReadExactlyAsync(body, cancellation);
            return JsonSerializer.Deserialize<JsonElement>(body);
        }

        throw new InvalidDataException("LSP header exceeds 8 KiB.");
    }

    public async Task WriteAsync(object message, CancellationToken cancellation, Action? onFrameStarted = null)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        byte[] header = Encoding.ASCII.GetBytes(FormattableString.Invariant($"Content-Length: {bytes.Length}\r\n\r\n"));
        await _writer.WaitAsync(cancellation);
        try
        {
            // Once a frame starts, finish writing it even if this version is superseded.
            cancellation.ThrowIfCancellationRequested();
            onFrameStarted?.Invoke();
            await output.WriteAsync(header);
            await output.WriteAsync(bytes);
            await output.FlushAsync();
        }
        finally
        {
            _writer.Release();
        }
    }

    public void Dispose()
    {
        _writer.Dispose();
        _input.Dispose();
    }
}
