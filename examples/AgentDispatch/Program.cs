using System;
using AgentDispatch;

// A host supplies the permissions and compares the approved revision
// with the current one. This example never executes a proposed tool.
Permission access = Permission.Read | Permission.Publish;
var read = Dispatch.Plan((Tool.Inspect, access));
var edit = Dispatch.Plan((Tool.ApplyPatch, access));
var publish = Dispatch.Plan((Tool.Publish, access));
Check(read == (Verdict.Allow, true));
Check(edit == (Verdict.Deny, false));
Check(publish == (Verdict.Review, false));
Check(!Dispatch.Ready([read.Status, edit.Status, publish.Status]));

var stale = Dispatch.CompleteChecked(publish.Status, approved: true, reviewed: 7, current: 8);
var fresh = Dispatch.CompleteChecked(publish.Status, approved: true, reviewed: 8, current: 8);
Check(!Dispatch.Ready([read.Status, stale]));
Check(Dispatch.Ready([read.Status, fresh]));
Check(!Dispatch.Ready([]));
Console.WriteLine($"Inspect = {read.Status}, edit = {edit.Status}, publish = {publish.Status}, stale review = {stale}.");

// Compare every wire permission byte and representative known and future
// tool numbers against a separate table. An unknown bit invalidates a grant.
int checkedPairs = 0;
foreach (short id in new short[] { short.MinValue, -1, 0, 1, 2, 3, 4, short.MaxValue })
{
    for (int bits = 0; bits <= byte.MaxValue; bits++)
    {
        Verdict expected = (id, bits) switch
        {
            (1, 1 or 3 or 5 or 7) => Verdict.Allow,
            (2, 2 or 3 or 6 or 7) => Verdict.Allow,
            (3, 4 or 5 or 6 or 7) => Verdict.Review,
            _ => Verdict.Deny
        };
        var decision = Dispatch.Plan(((Tool)id, (Permission)bits));
        Check(decision == (expected, expected == Verdict.Allow));
        checkedPairs++;
    }
}

for (int value = sbyte.MinValue; value <= sbyte.MaxValue; value++)
{
    var status = (Verdict)value;
    Check(Dispatch.Ready([Verdict.Allow, status]) == (status == Verdict.Allow));
    if (status == Verdict.Review)
    {
        Check(Dispatch.CompleteChecked(status, false, 0, 0) == Verdict.Deny);
        continue;
    }

    try
    {
        Dispatch.CompleteChecked(status, true, 0, 0);
    }
    catch (ArgumentException)
    {
        continue;
    }

    throw new InvalidOperationException("A review completed from an invalid state.");
}

Console.WriteLine($"Checked {checkedPairs} tool and permission combinations and all 256 verdict bytes.");

static void Check(bool valid)
{
    if (!valid)
    {
        throw new InvalidOperationException("The dispatch decision disagrees with the expected policy.");
    }
}
