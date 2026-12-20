using System;
using AgentFrames;

// Treat one whole transport message as one command. A review decision
// queues the original for a human. Only the preview belongs in the log.
byte[] proposal = [1, 2, 4, 7, 65, 10, 66, 10];
byte[] original = [.. proposal];
Span<byte> audit = stackalloc byte[256];
audit.Fill(0xA5);
Check(Commands.Classify(proposal) == Route.Review);
int written = Audit.PreviewChecked(proposal, audit);
Check(written == 4 && audit[..written].SequenceEqual(new byte[] { 7, 42, 42, 42 }));
Check(audit[written..].IndexOfAnyExcept((byte)0xA5) < 0);
Check(proposal.AsSpan().SequenceEqual(original));

try
{
    Audit.PreviewChecked(proposal, proposal.AsSpan(3, 4));
    throw new InvalidOperationException("The audit sink cannot point into the pending command.");
}
catch (ArgumentException)
{
    Check(proposal.AsSpan().SequenceEqual(original));
}

Check(Audit.PreviewChecked(null, audit) == 0);
Check(Audit.PreviewChecked(proposal, audit[..3]) == 0);
Check(Commands.Classify([]) == Route.Reject);
Check(Commands.Classify([1, 1, 1, 5, 10]) == Route.Reject);
Check(Commands.Classify([1, 2, 1, 7, 8, 10]) == Route.Reject);
Check(Commands.Classify([1, 2, 1, 7, 13]) == Route.Reject);

Span<byte> read = stackalloc byte[8];
for (int value = 0; value <= byte.MaxValue; value++)
{
    read.Fill(0xA5);
    Check(Outgoing.WriteRead((byte)value, read[..3]) == 0);
    Check(read.IndexOfAnyExcept((byte)0xA5) < 0);
    int count = Outgoing.WriteRead((byte)value, read);
    Check(count == (value == 0 ? 0 : 4));
    Check(read[count..].IndexOfAnyExcept((byte)0xA5) < 0);
    Check(count == 0 || Commands.Classify(read[..count]) == Route.Read && read[2] == value);
    Check(Commands.Classify([1, 1, (byte)value, 10]) == (value == 0 ? Route.Reject : Route.Read));
    Check(Commands.Classify([(byte)value, 1, 7, 10]) == (value == 1 ? Route.Read : Route.Reject));
    Check(Commands.Classify([1, (byte)value, 7, 10]) == (value == 1 ? Route.Read : Route.Reject));
    Check(Commands.Classify([1, 1, 7, (byte)value]) == (value == 10 ? Route.Read : Route.Reject));
}

// Vary the encoded count independently of the actual body, including a
// body one byte longer than the largest representable count.
int cases = 0;
for (int size = 0; size <= byte.MaxValue + 1; size++)
{
    // A client can construct the frame in place even if the header
    // overlaps the source. A failed attempt must not consume the body.
    byte[] buffer = new byte[size + 8];
    buffer.AsSpan().Fill(0xA5);
    for (int i = 0; i < size; i++)
    {
        buffer[i] = (byte)i;
    }

    byte[] before = [.. buffer];
    ReadOnlySpan<byte> body = buffer.AsSpan(0, size);
    Check(Outgoing.WriteProposal(body, buffer.AsSpan(0, size + 3)) == 0);
    Check(buffer.AsSpan().SequenceEqual(before));
    int count = Outgoing.WriteProposal(body, buffer);
    Check(count == (size is > 0 and <= byte.MaxValue ? size + 4 : 0));
    Check(buffer.AsSpan(count).SequenceEqual(before.AsSpan(count)));
    if (count != 0)
    {
        Check(Commands.Classify(buffer.AsSpan(0, count)) == Route.Review);
        Check(buffer.AsSpan(3, size).SequenceEqual(before.AsSpan(0, size)));
    }

    byte[] frame = new byte[size + 4];
    frame[0] = 1;
    frame[1] = 2;
    frame.AsSpan(3, size).Fill(7);
    frame[^1] = 10;
    for (int declared = 0; declared <= byte.MaxValue; declared++)
    {
        frame[2] = (byte)declared;
        bool valid = size > 0 && declared == size;
        Check(Commands.Classify(frame) == (valid ? Route.Review : Route.Reject));
        audit.Fill(0xA5);
        int length = Audit.PreviewChecked(frame, audit);
        Check(length == (valid ? size : 0));
        Check(audit[length..].IndexOfAnyExcept((byte)0xA5) < 0);
        Check(!valid || audit[0] == 7 && audit[1..length].IndexOfAnyExcept((byte)'*') < 0);
        Check(frame.AsSpan(3, size).IndexOfAnyExcept((byte)7) < 0);
        cases++;
    }
}

Console.WriteLine($"Checked {cases} proposal lengths. Masked the audit copy and preserved the request.");
Console.WriteLine("Round-tripped all read IDs and legal body sizes, including in-place framing.");

static void Check(bool condition)
{
    if (!condition)
    {
        throw new InvalidOperationException("Unexpected command route or audit bytes.");
    }
}
