using System;
using AgentCommands;

Check(Protocol.ParseChecked("call read\r\n"u8) == Route.Read);
Check(Protocol.ParseChecked("call apply_patch\r\n"u8) == Route.Review);
Check(Protocol.ParseChecked("call read.more\r\n"u8) == Route.Reject);
Check(Protocol.ParseChecked("call read\0\r\n"u8) == Route.Reject);
Check(Protocol.ParseChecked("call READ\r\n"u8) == Route.Reject);
Check(Protocol.ParseChecked("call \r\n"u8) == Route.Reject);
Check(Protocol.ParseChecked("call read\r\ncall apply_patch\r\n"u8) == Route.Reject);
// The second letter here is the Cyrillic small letter ie.
Check(Protocol.ParseChecked("call r\u0435ad\r\n"u8) == Route.Reject);
Invalid("read"u8);
Invalid("CALL read\r\n"u8);
Invalid("call read\n"u8);

ReadOnlySpan<byte> reviewed = "apply_patch\nfile.txt\n-old\n+new"u8;
byte[] pending = reviewed.ToArray();
Check(Protocol.SameProposal(reviewed, pending));
Check(!Protocol.SameProposal([], []));
Check(!Protocol.SameProposal(reviewed, pending.AsSpan(1)));
Check(!Protocol.SameProposal(reviewed, [.. pending, 0]));
pending[^1] ^= 1;
Check(!Protocol.SameProposal(reviewed, pending));

int edits = CheckEdits("read"u8, Route.Read) + CheckEdits("apply_patch"u8, Route.Review);
Console.WriteLine($"Read accepted. Patch queued for review. Rejected {edits} single-byte edits and a changed proposal.");

static int CheckEdits(ReadOnlySpan<byte> name, Route expected)
{
    Check(Protocol.Classify(name) == expected);
    Span<byte> scratch = stackalloc byte[name.Length + 1];
    int edits = 0;
    for (int i = 0; i <= name.Length; i++)
    {
        name[..i].CopyTo(scratch);
        name[i..].CopyTo(scratch[(i + 1)..]);
        for (int value = 0; value <= byte.MaxValue; value++)
        {
            scratch[i] = (byte)value;
            Check(Protocol.Classify(scratch) == Route.Reject);
            edits++;
        }

        if (i < name.Length)
        {
            name[(i + 1)..].CopyTo(scratch[i..]);
            Check(Protocol.Classify(scratch[..(name.Length - 1)]) == Route.Reject);
            edits++;
            name.CopyTo(scratch);
            for (int value = 0; value <= byte.MaxValue; value++)
            {
                if (name[i] == value) continue;
                scratch[i] = (byte)value;
                Check(Protocol.Classify(scratch[..name.Length]) == Route.Reject);
                edits++;
            }
        }
    }

    return edits;
}

static void Invalid(ReadOnlySpan<byte> line)
{
    try
    {
        Protocol.ParseChecked(line);
        throw new InvalidOperationException("Expected the framing guard to reject this input.");
    }
    catch (ArgumentException)
    {
    }
}

static void Check(bool condition)
{
    if (!condition) throw new InvalidOperationException("Unexpected tool routing decision.");
}
