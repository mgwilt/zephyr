using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Zephyr.ProofChecking;

/// <summary>The independent checker consumes obligations, never source code.</summary>
internal sealed partial record EvidenceQueries(
    string Digest,
    string? BinaryDigest,
    string? BindingsDigest,
    string? LockDigest,
    IReadOnlyList<EvidenceQuery> Queries)
{
    internal const int MaxQueries = 10_000;
    internal const int MaxBytes = 32 * 1024 * 1024;
    internal string? ReviewKind { get; init; }

    internal static byte[] ReadFile(string path)
    {
        using var stream = File.OpenRead(path);
        long length = stream.Length;
        if (length is <= 0 or > MaxBytes)
        {
            throw new CertificateException("Expected a nonempty file of at most 32 MiB.");
        }

        byte[] bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
        {
            throw new CertificateException("File length changed while reading.");
        }

        return bytes;
    }

    internal static EvidenceQueries Parse(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is <= 0 or > MaxBytes)
        {
            throw new CertificateException("Expected a nonempty evidence archive of at most 32 MiB.");
        }

        try
        {
            return ReadArchive(bytes);
        }
        catch (InvalidOperationException error)
        {
            // JsonDocument delays unescaping strings until first use. An
            // incomplete surrogate can reach GetString after a valid parse.
            throw new JsonException("Invalid text in the evidence archive.", error);
        }
    }

    private static EvidenceQueries ReadArchive(ReadOnlyMemory<byte> bytes)
    {
        using JsonDocument json = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        JsonElement root = json.RootElement;
        ReviewShape? review = Text(root, "schema") switch
        {
            "zephyr.evidence/v2" when !root.TryGetProperty("review", out _) => null,
            "zephyr.evidence/v3" => ReadReview(root),
            _ => throw new CertificateException("Unknown evidence format.")
        };
        string? binary = root.TryGetProperty("binary", out var artifact) ? ReadDigest(artifact, "sha256") : null;
        string? bindings = root.TryGetProperty("bindingsSha256", out _) ? ReadDigest(root, "bindingsSha256") : null;
        JsonElement settings = Property(root, "settings", JsonValueKind.Object);
        string? lockDigest = settings.TryGetProperty("lockSha256", out _) ? ReadDigest(settings, "lockSha256") : null;

        var facts = new List<EvidenceQuery>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement method in Property(root, "methods", JsonValueKind.Array).EnumerateArray())
        {
            string name = Text(method, "method");
            if (!names.Add(name))
            {
                throw new CertificateException("Evidence repeats a method.");
            }

            Property(method, "verified", JsonValueKind.True);
            bool hasDomain = false;
            int first = facts.Count;
            foreach (JsonElement check in Property(method, "obligations", JsonValueKind.Array).EnumerateArray())
            {
                bool domain = Text(check, "kind") == "domain";
                string layer = Text(check, "layer");
                hasDomain |= domain;
                if (Text(check, "outcome") != (domain ? "sat" : "unsat"))
                {
                    throw new CertificateException("The recorded obligation has no successful outcome.");
                }

                if (facts.Count >= MaxQueries)
                {
                    throw new CertificateException("Certificate query limit exceeded.");
                }

                facts.Add(new EvidenceQuery(name, layer, domain, Text(check, "query")));
            }

            if (!hasDomain)
            {
                throw new CertificateException($"Missing domain witness request for '{name}'.");
            }

            review?.Record(method, name, facts, first);
        }

        review?.CheckDependencies();
        if (facts.Count == 0)
        {
            throw new CertificateException("The archive does not contain any proof obligations.");
        }

        return new EvidenceQueries(Convert.ToHexStringLower(SHA256.HashData(bytes.Span)), binary, bindings, lockDigest, facts)
        {
            ReviewKind = review?.Kind
        };
    }

    private static string ReadDigest(JsonElement owner, string property)
    {
        string value = Text(owner, property);
        if (value.Length != 64 || value.AsSpan().ContainsAnyExcept("0123456789abcdef"))
        {
            throw new CertificateException($"Invalid digest for '{property}'.");
        }

        return value;
    }

    private static JsonElement Property(JsonElement owner, string name, JsonValueKind kind) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) && value.ValueKind == kind
            ? value : throw new CertificateException($"Expected '{name}' of type {kind}.");

    private static string Text(JsonElement owner, string name) =>
        Property(owner, name, JsonValueKind.String).GetString() is { Length: > 0 } value
            ? value : throw new CertificateException($"Expected a nonempty '{name}' string.");
}

internal sealed record EvidenceQuery(string Method, string Layer, bool Domain, string Formula);

internal sealed partial record Certificate(string Schema, string EvidenceSha256, QueryProof[] Proofs)
{
    internal const string Format = "zephyr.rup/v1";

    private static readonly JsonSerializerOptions s_json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 8
    };

    internal int Check(EvidenceQueries evidence, CancellationToken token = default)
    {
        if (Schema is not (Format or PackedFormat or ModelFormat) || EvidenceSha256 != evidence.Digest ||
            Proofs == null || Proofs.Length != evidence.Queries.Count ||
            (Schema == ModelFormat) != Array.Exists(Proofs, p => p?.Model != null || p?.Instances != null))
        {
            throw new CertificateException("The certificate does not match this evidence archive.");
        }

        // The original certificate formats predate recovery of an exact
        // low word. That optimization can change variable and clause
        // numbers, which the proof references by position. If resolution
        // fails on an affected query, check the entire archive once using
        // the original numbering. Never mix layouts within a certificate.
        bool reuseLowWords = true;
        string? originalError = null;
        int completed = 0;
        int steps = 0;
        while (completed < Proofs.Length)
        {
            token.ThrowIfCancellationRequested();
            EvidenceQuery query = evidence.Queries[completed];
            FormulaReader? reader = null;
            try
            {
                QueryProof proof = Proofs[completed] ?? throw new CertificateException("Missing query proof.");
                (reader, bool domain, QueryProof body) = Reconstruct(query, proof, reuseLowWords, token);
                ResolutionChecker.Check(reader.Circuit, domain, body, token);
                steps += body.Steps?.Length ?? 0;
                completed++;
            }
            catch (CertificateException error)
            {
                string message = $"Obligation {completed + 1} ({query.Method}, {query.Layer}): {error.Message}";
                if (reuseLowWords && reader is { ReusedLowWord: true })
                {
                    originalError = message;
                    reuseLowWords = false;
                    completed = 0;
                    steps = 0;
                    continue;
                }

                if (originalError != null && originalError != message)
                {
                    message = $"{originalError} Original circuit numbering also failed. {message}";
                }

                throw new CertificateException(message);
            }
        }

        return steps;
    }

    private static (FormulaReader Reader, bool Domain, QueryProof Body) Reconstruct(
        EvidenceQuery query, QueryProof proof, bool reuseLowWords, CancellationToken token)
    {
        if (proof.Model is { } model)
        {
            if (!query.Domain || proof.Assignment != null || proof.Instances != null)
            {
                throw new CertificateException("Unexpected domain model.");
            }

            FormulaReader challenge = FormulaReader.Challenge(query.Formula, model, token, reuseLowWords);
            return (challenge, false, new QueryProof(null, proof.Steps));
        }

        if (proof.Instances is { } instances)
        {
            if (query.Domain || proof.Assignment != null || instances.Length is 0 or > 512)
            {
                throw new CertificateException("Unexpected predicate instances.");
            }

            FormulaReader reader = FormulaReader.Observe(query.Formula, token, reuseLowWords);
            foreach (Instance instance in instances)
            {
                token.ThrowIfCancellationRequested();
                reader.ObserveIndex(instance);
            }

            return (reader, false, new QueryProof(null, proof.Steps));
        }

        return (FormulaReader.ReadQuery(query.Formula, token, forRefutation: !query.Domain, reuseLowWords), query.Domain, proof);
    }
}
