using System;
using AgentJournal;

// Exercise overlapping input and output in managed storage. Tail sentinels
// detect an accidental write beyond the staged record.
byte[] buffer = [42, 43, 44, 45, 46, 47, 48];
if (!Journal.TryStageChecked(7, buffer.AsSpan(0, 3), 1, buffer) ||
    buffer is not [7, 42, 43, 44, 1, 47, 48])
{
    throw new InvalidOperationException("The overlapping write changed the payload or the suffix.");
}

byte[] shortOutput = [11, 12, 13];
if (Journal.TryStageChecked(7, "log"u8, 1, shortOutput) || shortOutput is not [11, 12, 13])
{
    throw new InvalidOperationException("A short destination retained a partial journal entry.");
}

byte[] output = new byte[514];
for (int size = 0; size <= 512; size++)
{
    var payload = new byte[size];
    payload.AsSpan().Fill((byte)(size % 256));
    if (!Journal.TryStageChecked(9, payload, 2, output) ||
        output[0] != 9 || output[size + 1] != 2 || !payload.AsSpan().SequenceEqual(output.AsSpan(1, size)))
    {
        throw new InvalidOperationException($"Failed to stage a {size}-byte payload.");
    }
}

try
{
    Journal.TryStageChecked(3, new byte[513], 2, output);
    throw new InvalidOperationException("The checked boundary accepted an oversized record.");
}
catch (ArgumentException)
{
    Console.WriteLine("Journal staging passed for overlapping, short, empty, full and oversized records.");
}
