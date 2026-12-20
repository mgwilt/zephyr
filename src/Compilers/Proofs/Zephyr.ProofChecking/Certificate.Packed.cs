using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Zephyr.ProofChecking;

internal sealed partial record Certificate
{
    internal const string PackedFormat = "zephyr.rup/v2";
    internal const string ModelFormat = "zephyr.rup/v3";

    // All formats encode the same ordered RUP lines. Certificates without
    // model data or extra instances can still use the bootstrap formats.
    private sealed record PackedProof(string? Assignment, byte[]? Steps,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DomainModel? Model = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Instance[]? Instances = null);
    private sealed record PackedCertificate(string Schema, string EvidenceSha256, PackedProof[] Proofs);

    internal byte[] Serialize(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        bool models = Array.Exists(Proofs, p => p.Model != null || p.Instances != null);
        if (!models && Schema != PackedFormat)
        {
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(this, s_json);
            if (plain.Length <= EvidenceQueries.MaxBytes)
            {
                return plain;
            }
        }

        var proofs = new PackedProof[Proofs.Length];
        for (int i = 0; i < Proofs.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            QueryProof proof = Proofs[i];
            proofs[i] = new PackedProof(proof.Assignment, proof.Steps == null ? null : Pack(proof.Steps, token),
                proof.Model, proof.Instances);
        }

        var packed = new PackedCertificate(models ? ModelFormat : PackedFormat, EvidenceSha256, proofs);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(packed, s_json);
        return bytes.Length <= EvidenceQueries.MaxBytes ? bytes :
            throw new CertificateException("The packed certificate exceeds 32 MiB.");
    }

    internal static Certificate Parse(ReadOnlySpan<byte> bytes, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length is <= 0 or > EvidenceQueries.MaxBytes)
        {
            throw new CertificateException("Expected a certificate of at most 32 MiB.");
        }

        if (!IsPacked(bytes))
        {
            return JsonSerializer.Deserialize<Certificate>(bytes, s_json) ??
                throw new CertificateException("Missing proof certificate.");
        }

        if (JsonSerializer.Deserialize<PackedCertificate>(bytes, s_json) is not
            { Schema: PackedFormat or ModelFormat, Proofs.Length: <= EvidenceQueries.MaxQueries } packed)
        {
            throw new CertificateException("Invalid packed certificate or excessive query count.");
        }

        // Bound both array contents and the number of array headers before
        // allocating a line. The budgets apply across the entire archive.
        int words = EvidenceQueries.MaxBytes / 2;
        int lines = EvidenceQueries.MaxBytes / 32;
        var proofs = new QueryProof[packed.Proofs.Length];
        for (int i = 0; i < proofs.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            PackedProof proof = packed.Proofs[i] ?? throw new CertificateException("Missing packed proof.");
            proofs[i] = new QueryProof(proof.Assignment, proof.Steps == null ? null :
                Unpack(proof.Steps, ref words, ref lines, token), proof.Model, proof.Instances);
        }

        return new Certificate(packed.Schema, packed.EvidenceSha256, proofs);
    }

    // This pass only selects the wire type. Deserialize the whole document
    // with the same strict duplicate and unknown-property checks for both.
    private static bool IsPacked(ReadOnlySpan<byte> bytes)
    {
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = s_json.MaxDepth });
        while (reader.Read())
        {
            if (reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.PropertyName &&
                reader.ValueTextEquals("schema"u8))
            {
                return reader.Read() && reader.TokenType == JsonTokenType.String &&
                    (reader.ValueTextEquals(PackedFormat) || reader.ValueTextEquals(ModelFormat));
            }
        }

        return false;
    }

    // A line starts with its word count. Reset the delta at each line.
    // Include the separator and every hint, preserving their original order.
    private static byte[] Pack(int[][] steps, CancellationToken token)
    {
        var writer = new ArrayBufferWriter<byte>();
        foreach (int[] line in steps)
        {
            token.ThrowIfCancellationRequested();
            Write(writer, (uint)line.Length);
            int previous = 0;
            foreach (int word in line)
            {
                Write(writer, ProofEncoding.EncodeDelta(previous, word));
                previous = word;
            }
        }

        return writer.WrittenSpan.ToArray();
    }

    private static void Write(ArrayBufferWriter<byte> writer, uint value)
    {
        Span<byte> bytes = writer.GetSpan(5);
        int written = 0;
        do
        {
            bytes[written++] = ProofEncoding.FirstByte(value);
            value >>= 7;
        }
        while (value != 0);

        writer.Advance(written);
    }

    private static int[][] Unpack(ReadOnlySpan<byte> bytes, ref int words, ref int lines, CancellationToken token)
    {
        var result = new List<int[]>();
        while (!bytes.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            uint count = Take(ref bytes);
            if (count < 2 || count > words || count > bytes.Length || lines == 0)
            {
                throw new CertificateException("Invalid packed line length or exhausted proof budget.");
            }

            words -= (int)count;
            lines--;
            int[] line = new int[count];
            int previous = 0;
            for (int i = 0; i < line.Length; i++)
            {
                previous = ProofEncoding.DecodeDelta(previous, Take(ref bytes));
                line[i] = previous;
            }

            result.Add(line);
        }

        return [.. result];
    }

    private static uint Take(ref ReadOnlySpan<byte> bytes)
    {
        (uint value, int length) = ProofEncoding.Read(bytes);
        if (length == 0)
        {
            throw new CertificateException("Expected a complete, shortest-form packed integer.");
        }

        bytes = bytes[length..];
        return value;
    }
}
