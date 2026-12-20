using System;
using AgentDecisions;

var pool = (Tokens: 100, Slots: 3);
var denied = Planner.ReserveChecked(pool, (Approved: false, Estimate: 10));
if (denied != (false, 0, 100, 3))
{
    throw new InvalidOperationException("A denied call changed the pool.");
}

// Retrieval and review fit. The next build needs 80 tokens. A cheaper
// publish step depends on that build and must stay queued behind it.
int[] costs = [10, 25, 80, 5];
var plan = Planner.PrefixChecked(pool, costs);
var settlement = Planner.SettleChecked((plan.Charge, plan.Remaining), actual: 28);
if (plan != (2, 35, 65) || settlement != (7, 72))
{
    throw new InvalidOperationException("The ordered reservation or the completion report is inconsistent.");
}

Console.WriteLine($"Scheduled {plan.Count} calls, reserved {plan.Charge} tokens, refunded {settlement.Refund}. " +
    $"Balance is {settlement.Balance}.");

// Exercise the actual managed code and generated guards independently of
// the proof. Use a widened sum to check cases near the Int32 boundary.
int[] boundaries = [int.MinValue, -1, 0, 1, 2, 3, int.MaxValue - 1, int.MaxValue];
int tested = 0;
foreach (int tokens in new[] { 0, 1, 3, int.MaxValue })
{
    foreach (int slots in new[] { 0, 1, 2, 3, int.MaxValue })
    {
        foreach (int first in boundaries)
        {
            foreach (int second in boundaries)
            {
                foreach (int last in boundaries)
                {
                    int[] requests = [first, second, last];
                    var batch = Planner.PrefixChecked((tokens, slots), requests);
                    int count = 0;
                    long total = 0;
                    foreach (int request in requests)
                    {
                        if (count == slots || request <= 0 || total + request > tokens)
                        {
                            break;
                        }

                        count++;
                        total += request;
                    }

                    if (batch != (count, total, tokens - total))
                    {
                        throw new InvalidOperationException("The runtime result disagrees with the widened calculation.");
                    }

                    tested++;
                }
            }
        }
    }
}

RequireRejection(() => Planner.PrefixChecked((-1, 1), costs));
RequireRejection(() => Planner.ReserveChecked((1, -1), (true, 1)));
RequireRejection(() => Planner.SettleChecked((1, int.MaxValue), 0));
RequireRejection(() => Planner.SettleChecked((1, 5), 2));
Console.WriteLine($"Checked {tested} ordered batches and rejected four invalid boundary calls.");

static void RequireRejection(Action invoke)
{
    try
    {
        invoke();
    }
    catch (ArgumentException)
    {
        return;
    }

    throw new InvalidOperationException("The generated guard accepted an invalid request.");
}
