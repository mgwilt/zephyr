using System;
using AgentEnvelope;

// The review store supplies an immutable copy of the approved patch, its
// request ID and the exact base revision. Treat the entire frame as input.
const ulong Request = 0xFEDCBA9876543210;
const uint Revision = 0x80010203;
ReadOnlySpan<byte> reviewed = "+retry = 3\n"u8;
byte[] packet = new byte[16 + reviewed.Length];
reviewed.CopyTo(packet.AsSpan(16));
Check(Patch.TrySeal(packet, Request, Revision));
ReadOnlySpan<byte> header = [1, 0, 11, 3, 2, 1, 128, 254, 220, 186, 152, 118, 84, 50, 16, 2];
Check(packet.AsSpan(0, 16).SequenceEqual(header));
Check(packet.AsSpan(16).SequenceEqual(reviewed));
Check(Patch.Matches(packet, reviewed, Request, Revision));
Check(!Patch.Matches(packet, reviewed, Request, Revision - 1));
Check(!Patch.Matches(packet, reviewed, Request - 1, Revision));
Check(!Patch.Matches(packet, reviewed[..^1], Request, Revision));
Check(!Patch.Matches(packet, "+retry = 4\n"u8, Request, Revision));

int rejected = 0;
for (int index = 0; index < packet.Length; index++)
{
    for (int bit = 0; bit < 8; bit++)
    {
        byte mask = (byte)(1 << bit);
        packet[index] ^= mask;
        Check(!Patch.Matches(packet, reviewed, Request, Revision));
        packet[index] ^= mask;
        rejected++;
    }

    Check(!Patch.Matches(packet.AsSpan(0, index), reviewed, Request, Revision));
}

Console.WriteLine($"Matched the approved patch. Rejected {rejected} single-bit edits and every truncated frame.");

// The length field is 16 bits. Neither an empty patch nor a wrapped
// length is a valid request. Rejection must leave all bytes intact.
byte[] storage = new byte[16 + ushort.MaxValue + 1];
foreach (int length in new[] { 0, 1, 15, 16, 17, 271, 272, storage.Length - 1, storage.Length })
{
    storage.AsSpan().Fill(0xA5);
    Span<byte> frame = storage.AsSpan(0, length);
    Check(!Patch.TrySeal(frame, 0, Revision));
    Check(storage.AsSpan().IndexOfAnyExcept((byte)0xA5) < 0);
    bool valid = length > 16 && length < storage.Length;
    Check(Patch.TrySeal(frame, Request, Revision) == valid);
    Check(storage.AsSpan(valid ? 16 : 0).IndexOfAnyExcept((byte)0xA5) < 0);
    if (valid)
    {
        byte[] body = frame[16..].ToArray();
        Check(Patch.Matches(frame, body, Request, Revision));
        body[^1]++;
        Check(!Patch.Matches(frame, body, Request, Revision));
    }
}

// Only acknowledge after the trusted host has applied the exact approved
// bytes and consumed the request atomically. This example models the bytes.
Span<byte> response = stackalloc byte[12];
for (int length = 0; length <= response.Length; length++)
{
    response.Fill(0xA5);
    Span<byte> receipt = response[..length];
    Check(!Patch.TryAcknowledge(receipt, 0));
    Check(response.IndexOfAnyExcept((byte)0xA5) < 0);
    Check(Patch.TryAcknowledge(receipt, Request) == (length >= 9));
    Check(response[(length >= 9 ? 9 : 0)..].IndexOfAnyExcept((byte)0xA5) < 0);
    Check(Patch.Acknowledged(receipt) == (length >= 9 ? Request : 0));
}

for (int length = 0; length < 9; length++)
{
    Check(Patch.Acknowledged(response[..length]) == 0);
}

Console.WriteLine("Checked maximum-size payloads, unchanged failed writes and truncated acknowledgments.");

static void Check(bool valid)
{
    if (!valid)
    {
        throw new InvalidOperationException("Unexpected patch protocol behavior.");
    }
}
