using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Zephyr.ProofChecking;

/// <summary>The independent checker consumes obligations, never source code.</summary>
internal sealed record EvidenceQueries(
    string Digest,
    string? BinaryDigest,
    string? BindingsDigest,
    string? LockDigest,
    IReadOnlyList<EvidenceQuery> Queries)
{
    internal const int MaxQueries = 10_000;
    internal const int MaxBytes = 32 * 1024 * 1024;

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
        if (Text(root, "schema") != "zephyr.evidence/v2")
        {
            throw new CertificateException("Unknown evidence format.");
        }

        string? binary = root.TryGetProperty("binary", out var artifact) ? ReadDigest(artifact, "sha256") : null;
        string? bindings = root.TryGetProperty("bindingsSha256", out _) ? ReadDigest(root, "bindingsSha256") : null;
        JsonElement settings = Property(root, "settings", JsonValueKind.Object);
        string? review = settings.TryGetProperty("lockSha256", out _) ? ReadDigest(settings, "lockSha256") : null;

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
            foreach (JsonElement check in Property(method, "obligations", JsonValueKind.Array).EnumerateArray())
            {
                bool domain = Text(check, "kind") == "domain";
                hasDomain |= domain;
                if (Text(check, "outcome") != (domain ? "sat" : "unsat"))
                {
                    throw new CertificateException("The recorded obligation has no successful outcome.");
                }

                if (facts.Count >= MaxQueries)
                {
                    throw new CertificateException("Certificate query limit exceeded.");
                }

                facts.Add(new EvidenceQuery(name, Text(check, "layer"), domain, Text(check, "query")));
            }

            if (!hasDomain)
            {
                throw new CertificateException($"Missing domain witness request for '{name}'.");
            }
        }

        if (facts.Count == 0)
        {
            throw new CertificateException("The archive does not contain any proof obligations.");
        }

        return new EvidenceQueries(Convert.ToHexStringLower(SHA256.HashData(bytes.Span)), binary, bindings, review, facts);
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

        int steps = 0;
        for (int i = 0; i < Proofs.Length; i++)
        {
            EvidenceQuery query = evidence.Queries[i];
            try
            {
                QueryProof proof = Proofs[i] ?? throw new CertificateException("Missing query proof.");
                if (proof.Model is { } model)
                {
                    if (!query.Domain || proof.Assignment != null || proof.Instances != null)
                    {
                        throw new CertificateException("Unexpected domain model.");
                    }

                    FormulaReader challenge = FormulaReader.Challenge(query.Formula, model, token);
                    ResolutionChecker.Check(challenge.Circuit, false, new QueryProof(null, proof.Steps), token);
                }
                else if (proof.Instances is { } instances)
                {
                    if (query.Domain || proof.Assignment != null || instances.Length is 0 or > 512)
                    {
                        throw new CertificateException("Unexpected predicate instances.");
                    }

                    FormulaReader reader = FormulaReader.Observe(query.Formula, token);
                    foreach (Instance instance in instances)
                    {
                        token.ThrowIfCancellationRequested();
                        reader.ObserveIndex(instance);
                    }

                    ResolutionChecker.Check(reader.Circuit, false, new QueryProof(null, proof.Steps), token);
                }
                else
                {
                    BooleanCircuit formula = FormulaReader.Parse(query.Formula, token, forRefutation: !query.Domain);
                    ResolutionChecker.Check(formula, query.Domain, proof, token);
                }

                steps += proof.Steps?.Length ?? 0;
            }
            catch (CertificateException error)
            {
                throw new CertificateException($"Obligation {i + 1} ({query.Method}, {query.Layer}): {error.Message}");
            }
        }

        return steps;
    }
}
