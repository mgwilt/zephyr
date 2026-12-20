using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentTelemetry;

if (args is ["--stdin"])
{
    // Only the public value goes to the serializer. Never echo the
    // completion record or a parser exception, even for rejected input.
    var options = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };
    using Stream stream = Console.OpenStandardInput();
    if (ReadSample(stream, options) is not { } sample)
    {
        Console.Error.WriteLine("Invalid completion.");
        return 1;
    }

    Console.WriteLine(JsonSerializer.Serialize(sample, options));
    return 0;
}

if (args.Length != 0)
{
    Console.Error.WriteLine("Usage: AgentTelemetry [--stdin]");
    return 2;
}

long[] ids = [long.MinValue, -1, 0, 1, 42, long.MaxValue];
uint[] sizes = [0, 1, 1023, 1024, 1025, 8191, 8192, 8193, uint.MaxValue];
var groups = new Dictionary<(byte Tool, byte Band, bool Ok), Sample>();
var colors = new Dictionary<byte, byte>();
int count = 0;
for (int tool = 0; tool <= byte.MaxValue; tool++)
{
    foreach (long id in ids)
    {
        foreach (uint bytes in sizes)
        {
            for (int flags = 0; flags < 4; flags++)
            {
                bool allowed = (flags & 1) != 0;
                bool succeeded = (flags & 2) != 0;
                byte category = allowed ? (byte)(tool is 1 or 2 ? tool : 3) : (byte)0;
                byte band = allowed ? (byte)(bytes switch { < 1024 => 1, < 8192 => 2, _ => 3 }) : (byte)0;
                var key = (category, band, allowed && succeeded);
                var input = new Completion(id, bytes, (byte)tool, allowed, succeeded);
                Sample result = Dashboard.Project(input);
                if ((result.Category, result.SizeBand, result.Succeeded) != key ||
                    result.Color > 7 || (result.Color == 0) != !allowed ||
                    groups.TryGetValue(key, out Sample prior) && result != prior ||
                    colors.TryGetValue(category, out byte color) && result.Color != color)
                {
                    throw new InvalidOperationException("The sample violates the dashboard contract.");
                }

                groups[key] = result;
                colors[category] = result.Color;
                count++;
            }
        }
    }
}

Console.WriteLine($"Checked {count} completions across {groups.Count} public observations.");
return 0;

static Sample? ReadSample(Stream stream, JsonSerializerOptions options)
{
    Span<byte> bytes = stackalloc byte[4097];
    int length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
    if (length == bytes.Length)
    {
        return null;
    }

    try
    {
        return JsonSerializer.Deserialize<Input>(bytes[..length], options) is { } item
            ? Dashboard.Project(new Completion(item.RequestId, item.Bytes, item.Tool, item.Allowed, item.Succeeded))
            : null;
    }
    catch (JsonException)
    {
        return null;
    }
}

internal sealed record Input(long RequestId, uint Bytes, byte Tool, bool Allowed, bool Succeeded);
