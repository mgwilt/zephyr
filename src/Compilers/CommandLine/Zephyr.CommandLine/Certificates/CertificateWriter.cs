using System;
using System.Collections.Generic;
using System.Threading;
using Zephyr.ProofChecking;

namespace Zephyr.CommandLine;

internal static class CertificateWriter
{
    internal static byte[] Create(ReadOnlyMemory<byte> archive, int timeoutMilliseconds, CancellationToken token)
    {
        EvidenceQueries evidence = EvidenceQueries.Parse(archive);
        var proofs = new List<QueryProof>();
        long size = 0;
        foreach (EvidenceQuery query in evidence.Queries)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                BooleanCircuit circuit = FormulaReader.Parse(query.Formula, token, forRefutation: !query.Domain);
                var search = new ProofSearch(circuit.VariableCount, timeoutMilliseconds, token);
                QueryProof proof = search.Solve(circuit);
                if (query.Domain != (proof.Assignment != null))
                {
                    throw new CertificateException("The independent search could not establish the recorded outcome.");
                }

                proofs.Add(proof);
                size += proof.Assignment?.Length ?? 0;
                foreach (int[] line in proof.Steps ?? [])
                {
                    size += 2L * line.Length;
                }

                if (size > EvidenceQueries.MaxBytes)
                {
                    throw new CertificateException("The certificate exceeds the archive size limit.");
                }
            }
            catch (CertificateException error)
            {
                throw new CertificateException($"Obligation {proofs.Count + 1} ({query.Method}, {query.Layer}): {error.Message}");
            }
        }

        var result = new Certificate(Certificate.Format, evidence.Digest, [.. proofs]);
        byte[] bytes = result.Serialize(token);
        // Check exactly the bytes that will be published. Generation is
        // fallible and does not authorize a proof on its own.
        Certificate.Parse(bytes, token).Check(evidence, token);
        return bytes;
    }
}
