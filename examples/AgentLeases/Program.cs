using System;
using AgentLeases;

// A worker times out, is approved to retry, then delivers the old success.
// The store must atomically apply each transition to the current lease.
const long Worker = 37;
Lease waiting = default;
Check(Work.ClaimChecked(waiting, Worker, 0, approved: false) == waiting);
Lease running = Work.ClaimChecked(waiting, Worker, 0, approved: true);
Lease retry = Work.RestartChecked(running, Worker, running.Generation, approved: true);
Check(retry == new Lease(Worker, 2, 2, Phase.Running, false));
Lease stale = Work.FinishChecked(retry, Worker, running.Generation, success: true);
Check(stale == retry);
Lease completed = Work.FinishChecked(retry, Worker, retry.Generation, success: true);
Check(completed == new Lease(0, 2, 2, Phase.Completed, true));
Check(Work.FinishChecked(completed, Worker, retry.Generation, success: true) == completed);
Check(Work.ClaimChecked(completed, Worker, 2, approved: true) == completed);
Console.WriteLine($"Ignored generation {running.Generation}. Charged generation {completed.Generation} once.");

Lease failed = Work.FinishChecked(running, Worker, running.Generation, success: false);
Check(Work.RetryChecked(failed));
Check(!Work.RetryChecked(waiting));
Check(!Work.RetryChecked(failed with { Attempts = ushort.MaxValue }));
Reject(() => Work.RestartChecked(running, Worker, 1, approved: false));
Reject(() => Work.RestartChecked(running, Worker + 1, 1, approved: true));
Reject(() => Work.RestartChecked(retry, Worker, 1, approved: true));
Reject(() => Work.RetryChecked(running with { Charged = true }));
Reject(() => Work.RetryChecked(waiting with { State = (Phase)255 }));

// Exercise all event choices over representative generation, worker and
// attempt boundaries. The specification ranges over the full input space.
int scenarios = 0;
foreach (long worker in new long[] { long.MinValue, -1, 1, long.MaxValue })
{
    foreach (uint generation in new uint[] { 0, 42, uint.MaxValue - 1, uint.MaxValue })
    {
        foreach (ushort attempts in new ushort[] { 0, 1, ushort.MaxValue - 1, ushort.MaxValue })
        {
            Lease initial = new(0, generation, attempts, Phase.Waiting, false);
            Lease claim = Work.ClaimChecked(initial, worker, generation, approved: true);
            if (generation == uint.MaxValue || attempts == ushort.MaxValue)
            {
                Check(claim == initial);
                continue;
            }

            Check(claim == new Lease(worker, generation + 1, (ushort)(attempts + 1), Phase.Running, false));
            foreach (long sender in new[] { worker, 0, ~worker })
            {
                foreach (uint seen in new[] { generation, claim.Generation, claim.Generation ^ 0x80000000u })
                {
                    foreach (bool success in new[] { false, true })
                    {
                        Lease next = Work.FinishChecked(claim, sender, seen, success);
                        Lease expected = sender == worker && seen == claim.Generation
                            ? new Lease(0, claim.Generation, claim.Attempts, success ? Phase.Completed : Phase.Waiting, success)
                            : claim;
                        Check(next == expected);
                        scenarios++;
                    }
                }
            }
        }
    }
}

Console.WriteLine($"Checked {scenarios} completion events, saturated counters and five malformed transitions.");

static void Check(bool valid)
{
    if (!valid)
    {
        throw new InvalidOperationException("Unexpected lease transition.");
    }
}

static void Reject(Action action)
{
    try
    {
        action();
    }
    catch (ArgumentException)
    {
        return;
    }

    throw new InvalidOperationException("Invalid lease or restart reached the policy.");
}
