using System;
using AgentAllowance;

// Agent-supplied estimates arrive as ordinary integers. The public guard
// enforces both the wire range and the relationship to the host's limit.
int tokens = Budget.GrantChecked(budget: 1_000, spent: 950, requested: 120);
Check(tokens == 50);
Check(Budget.RemainingChecked(1_000, 950 + tokens) == 0);
Check(Budget.GrantChecked(1_000_000, 0, 1_000_000) == 1_000_000);

byte[] queue = [5, 9, 1, 7, 3];
int start = 0;
while (start < queue.Length)
{
    int end = Budget.NextChecked(queue, start, slots: 2);
    Check(end > start && end - start <= 2 && end <= queue.Length);
    Console.WriteLine($"Schedule requests {string.Join(", ", queue[start..end])}");
    start = end;
}

int checkedWindows = 0;
for (int length = 0; length <= 32; length++)
{
    var work = new byte[length];
    for (int offset = 0; offset <= length; offset++)
    {
        for (int slots = 0; slots <= 33; slots++)
        {
            int next = Budget.NextChecked(work, offset, slots);
            Check(Budget.Window(next - offset, offset, length));
            Check(next == Math.Min(offset + slots, length));
            checkedWindows++;
        }
    }
}

Reject(() => Budget.GrantChecked(1_000, 1_001, 1));
Reject(() => Budget.GrantChecked(-1, 0, 100));
Reject(() => Budget.GrantChecked(1, 0, 1_000_001));
Reject(() => Budget.NextChecked(queue, 6, 1));
Reject(() => Budget.NextChecked(queue, 0, -1));
Console.WriteLine($"Granted {tokens} tokens. Checked {checkedWindows} queue windows and five rejected requests.");

static void Check(bool valid)
{
    if (!valid)
    {
        throw new InvalidOperationException("The scheduler disagrees with its host.");
    }
}

static void Reject(Action attempt)
{
    try
    {
        attempt();
    }
    catch (ArgumentException)
    {
        return;
    }

    throw new InvalidOperationException("The boundary admitted an invalid request.");
}
