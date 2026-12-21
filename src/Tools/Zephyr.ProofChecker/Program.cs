using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Zephyr.ProofChecking;

namespace Zephyr.ProofChecker;

internal static class Program
{
    private const string Usage = """
        zephyr-check EVIDENCE CERTIFICATE [--binary FILE] [--bindings FILE]
                     [--lock FILE] [--expect SHA256] [--json]

        Check all archived formulas without Roslyn, Z3 or proof search.
        Supply each recorded binary, binding file and review lock. Use --expect with a
        trusted evidence digest to pin the extraction. Checking formulas
        alone does not establish that they came from a particular source.
        """;

    public static int Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, interrupt) =>
        {
            interrupt.Cancel = true;
            stop.Cancel();
        };

        return Run(args, Console.Out, Console.Error, stop.Token);
    }

    internal static int Run(string[] args, TextWriter output, TextWriter error, CancellationToken token = default)
    {
        if (args is ["--help" or "-h"])
        {
            output.WriteLine(Usage);
            return 0;
        }

        bool json = false;
        try
        {
            if (args.Length < 2)
            {
                throw new ArgumentException(Usage);
            }

            string? binary = null;
            string? bindings = null;
            string? review = null;
            string? expected = null;
            for (int i = 2; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--binary" when binary == null && i + 1 < args.Length:
                        binary = args[++i];
                        break;
                    case "--bindings" when bindings == null && i + 1 < args.Length:
                        bindings = args[++i];
                        break;
                    case "--lock" when review == null && i + 1 < args.Length:
                        review = args[++i];
                        break;
                    case "--expect" when expected == null && i + 1 < args.Length:
                        expected = args[++i];
                        break;
                    case "--json" when !json:
                        json = true;
                        break;
                    default:
                        throw new ArgumentException(Usage);
                }
            }

            token.ThrowIfCancellationRequested();
            EvidenceQueries evidence = EvidenceQueries.Parse(EvidenceQueries.ReadFile(args[0]));
            if (expected != null && !string.Equals(expected, evidence.Digest, StringComparison.OrdinalIgnoreCase))
            {
                throw new CertificateException("The evidence differs from the pinned digest.");
            }

            CheckFile("--binary", binary, evidence.BinaryDigest);
            CheckFile("--bindings", bindings, evidence.BindingsDigest);
            CheckFile("--lock", review, evidence.LockDigest, asText: true);

            Certificate certificate = Certificate.Parse(EvidenceQueries.ReadFile(args[1]), token);
            int derived = certificate.Check(evidence, token);
            int domains = evidence.Queries.Count(q => q.Domain);
            output.WriteLine(json ? JsonSerializer.Serialize(new
            {
                success = true,
                certificateSchema = certificate.Schema,
                reviewKind = evidence.ReviewKind,
                evidenceSha256 = evidence.Digest,
                binarySha256 = evidence.BinaryDigest,
                bindingsSha256 = evidence.BindingsDigest,
                lockSha256 = evidence.LockDigest,
                obligations = evidence.Queries.Count,
                domains,
                quantifiedDomains = certificate.Proofs.Count(proof => proof.Model != null),
                additionalInstances = certificate.Proofs.Sum(proof => proof.Instances?.Length ?? 0),
                derivedClauses = derived
            }) : $"Checked {evidence.Queries.Count} archived obligations, {domains} domain " +
                $"{(domains == 1 ? "witness" : "witnesses")}, {derived} derived clauses. Evidence SHA256 {evidence.Digest}");
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (Exception exception) when (exception is CertificateException or JsonException or IOException or
            UnauthorizedAccessException or ArgumentException)
        {
            if (json)
            {
                output.WriteLine(JsonSerializer.Serialize(new { success = false, error = exception.Message }));
            }
            else
            {
                error.WriteLine($"zephyr-check: {exception.Message}");
            }

            return exception is CertificateException or JsonException ? 1 : 2;
        }
    }

    private static void CheckFile(string option, string? path, string? digest, bool asText = false)
    {
        if (path == null)
        {
            if (digest != null)
            {
                throw new CertificateException($"Supply the recorded file with {option}.");
            }

            return;
        }

        if (digest == null)
        {
            throw new CertificateException($"The archive has no file for {option}.");
        }

        // Evidence v2 hashes decoded lock text. Object and binding
        // digests cover every byte, including byte-order marks.
        using FileStream stream = File.OpenRead(path);
        using var reader = asText ? new StreamReader(stream) : null;
        byte[] hash = reader != null ? SHA256.HashData(Encoding.UTF8.GetBytes(reader.ReadToEnd())) : SHA256.HashData(stream);
        if (Convert.ToHexStringLower(hash) != digest)
        {
            throw new CertificateException($"The file supplied for {option} differs from the evidence.");
        }
    }
}
