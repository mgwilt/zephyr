using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Zephyr.ProofChecking;

internal sealed partial record EvidenceQueries
{
    private static ReviewShape ReadReview(JsonElement root)
    {
        JsonElement reference = Property(root, "review", JsonValueKind.Object);
        string kind = Text(reference, "kind");
        if (kind is not ("compare" or "refine") || root.TryGetProperty("nativeTarget", out _) ||
            root.TryGetProperty("nativeEntryPoint", out _) ||
            root.TryGetProperty("bindingsSha256", out _))
        {
            throw new CertificateException("Expected a managed comparison or refinement.");
        }

        JsonElement settings = Property(root, "settings", JsonValueKind.Object);
        bool checkIl = settings.TryGetProperty("checkIl", out JsonElement value) &&
            value.ValueKind == JsonValueKind.True;
        if (!checkIl)
        {
            Property(settings, "checkIl", JsonValueKind.False);
            if (kind == "compare" || root.TryGetProperty("binary", out _))
            {
                throw new CertificateException("A comparison or a binary needs CIL evidence.");
            }
        }

        // Check the shape and coverage of the archive. Establishing these
        // identities against source still requires a trusted extraction.
        foreach (JsonElement side in new[] { reference, root })
        {
            foreach (string name in new[] { "sources", "compilerInputs", "references" })
            {
                JsonElement files = Property(side, name, JsonValueKind.Array);
                if (files.GetArrayLength() == 0)
                {
                    throw new CertificateException($"Missing {name} in review evidence.");
                }

                foreach (JsonElement file in files.EnumerateArray())
                {
                    Text(file, "path");
                    ReadDigest(file, "sha256");
                }
            }
        }

        return new ReviewShape(kind, checkIl);
    }

    // A proof procedure belongs to only one revision. Executable methods
    // share a name but have distinct calls and satisfiable input domains.
    private sealed class ReviewShape(string kind, bool checkIl)
    {
        private readonly HashSet<string> _reference = new(StringComparer.Ordinal);
        private readonly HashSet<string> _candidate = new(StringComparer.Ordinal);
        private readonly HashSet<string> _referenceCalls = new(StringComparer.Ordinal);
        private readonly HashSet<string> _candidateCalls = new(StringComparer.Ordinal);
        private bool _paired;

        internal string Kind { get; } = kind;

        internal void Record(JsonElement method, string name, IReadOnlyList<EvidenceQuery> facts, int first)
        {
            bool referenceOnly = name.StartsWith("$reference.", StringComparison.Ordinal);
            bool lemma = Property(method, "contracts", JsonValueKind.Array).EnumerateArray()
                .Any(c => c.ValueKind == JsonValueKind.String && c.ValueEquals("Lemma"));
            if (method.TryGetProperty("isLemma", out JsonElement marker)
                ? marker.ValueKind != (lemma ? JsonValueKind.True : JsonValueKind.False) : lemma)
            {
                throw new CertificateException($"Incorrect proof procedure marker for '{name}'.");
            }

            if (lemma)
            {
                string layer = referenceOnly ? "reference" : "lemma";
                for (int i = first; i < facts.Count; i++)
                {
                    if (facts[i].Layer != layer)
                    {
                        throw new CertificateException($"Wrong revision for proof procedure '{name}'.");
                    }
                }

                (referenceOnly ? _reference : _candidate).Add(name);
                Calls(method, "dependencies", referenceOnly ? _referenceCalls : _candidateCalls);
                return;
            }

            if (referenceOnly)
            {
                throw new CertificateException($"Expected a paired method for '{name}'.");
            }

            if (checkIl)
            {
                ReadDigest(method, "cilSha256");
            }

            bool reference = false;
            bool candidate = false;
            bool relation = false;
            for (int i = first; i < facts.Count; i++)
            {
                EvidenceQuery fact = facts[i];
                switch (fact.Layer)
                {
                    case "reference": reference |= fact.Domain; break;
                    case "source": candidate |= fact.Domain; break;
                    case "cil" or "guard" when checkIl: break;
                    case "comparison" when Kind == "compare": relation = true; break;
                    case "refinement" when Kind == "refine": relation |= fact.Domain; break;
                    default: throw new CertificateException($"Unexpected layer '{fact.Layer}' for '{name}'.");
                }
            }

            if (!reference || !candidate || !relation)
            {
                throw new CertificateException($"A review needs both input domains and a relation proof for '{name}'.");
            }

            _paired = true;
            _reference.Add(name);
            _candidate.Add(name);
            Calls(method, "reviewedDependencies", _referenceCalls);
            Calls(method, "dependencies", _candidateCalls);
        }

        private static void Calls(JsonElement method, string property, HashSet<string> calls)
        {
            foreach (JsonElement call in Property(method, property, JsonValueKind.Array).EnumerateArray())
            {
                if (call.ValueKind != JsonValueKind.String || call.GetString() is not { Length: > 0 } name)
                {
                    throw new CertificateException($"Expected a method name in '{property}'.");
                }

                calls.Add(name);
                if (calls.Count > MaxQueries)
                {
                    throw new CertificateException("Review dependency limit exceeded.");
                }
            }
        }

        internal void CheckDependencies()
        {
            if (!_paired || !_referenceCalls.IsSubsetOf(_reference) || !_candidateCalls.IsSubsetOf(_candidate))
            {
                throw new CertificateException("Incomplete methods or proof dependencies in review evidence.");
            }
        }
    }
}
