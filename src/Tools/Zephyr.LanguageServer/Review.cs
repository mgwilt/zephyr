using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Zephyr.Verification;

namespace Zephyr.LanguageServer;

/// <summary>Immutable review supplied over LSP. No paths are resolved by the server.</summary>
internal sealed record Review(ContractLock Contract, string Text, string Hash)
{
    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static Review Read(JsonElement value)
    {
        string text = value.GetProperty("lockText").GetString() ?? throw new ArgumentException("Missing review text.");
        return Create(JsonSerializer.Deserialize<ContractLock>(text, s_json) ?? throw new ArgumentException("Missing lock."));
    }

    public static Review Create(ContractLock contract)
    {
        contract.Validate();
        string text = JsonSerializer.Serialize(contract, s_json);
        return new Review(contract, text, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
    }
}

/// <summary>Pins belong to this client session and survive closing a buffer. Replacing a pin requires an explicit clear.</summary>
internal sealed class ReviewRegistry
{
    private readonly Dictionary<string, Review> _reviews = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, Review> Reviews => _reviews;

    public void Restore(JsonElement pins)
    {
        var restored = new Dictionary<string, Review>(StringComparer.Ordinal);
        foreach (JsonElement item in pins.EnumerateArray())
        {
            string? scope = item.GetProperty("scope").GetString();
            if (string.IsNullOrWhiteSpace(scope))
            {
                throw new ArgumentException("Expected a document or group URI.");
            }

            restored.Add(scope, Review.Read(item));
        }

        ValidateSize(restored);
        foreach ((string scope, Review review) in restored)
        {
            _reviews.Add(scope, review);
        }
    }

    public object Update(string scope, JsonElement parameters, Analysis? current)
    {
        string? action = parameters.GetProperty("action").GetString();
        if (action == "clear")
        {
            _reviews.Remove(scope);
            return new { scope, lockText = (string?)null };
        }

        if (_reviews.ContainsKey(scope))
        {
            throw new ArgumentException("A review is already pinned. Clear it explicitly before selecting another.");
        }

        Review review = action switch
        {
            "load" => Review.Read(parameters),
            "pin" when current?.Result.Success == true => Review.Create(ContractLock.Create(current.Result)),
            "pin" => throw new ArgumentException("Wait for this revision and all documents in its group to verify before pinning."),
            _ => throw new ArgumentException("Use pin, load or clear.")
        };
        ValidateSize(_reviews.Append(new KeyValuePair<string, Review>(scope, review)));
        _reviews.Add(scope, review);
        return new { scope, lockText = review.Text, hash = review.Hash, methodCount = review.Contract.Methods.Length };
    }

    private static void ValidateSize(IEnumerable<KeyValuePair<string, Review>> reviews)
    {
        // Leave space for initialization capabilities and JSON string escaping
        // when the client restores all pins after a language server restart.
        if (reviews.Sum(item => (long)item.Value.Text.Length + Encoding.UTF8.GetByteCount(item.Key) + 64) > 2 * 1024 * 1024)
        {
            throw new ArgumentException("The editor supports up to 2 MiB of pinned contracts. Use the CLI for larger reviews.");
        }
    }
}
