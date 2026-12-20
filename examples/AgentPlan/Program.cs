using System;

namespace AgentPlan;

internal static class Program
{
    public static void Main()
    {
        // The host owns the snapshot. A malformed later entry must also
        // prevent dispatching an earlier, individually approved operation.
        Check([1, 2], 0, true);
        Check([1, 2], 1, false);
        Check([1, 2, 0], 0, false);
        Check([1, 2, 255], 0, false);
        Check([], 0, false);
        Check([1], int.MinValue, false);
        Check([1], int.MaxValue, false);

        // Vary each possible wire byte on either side of an approval.
        for (int code = 0; code <= byte.MaxValue; code++)
        {
            bool known = code is 1 or 2;
            Check([1, (byte)code], 0, known);
            Check([(byte)code, 1], 1, known);
            Check([(byte)code], 0, code == 1);
        }

        int plans = 0;
        for (int length = 0; length <= 6; length++)
        {
            Visit(new byte[length], 0);
        }

        Console.WriteLine($"Checked all 256 decision bytes and {plans} short approval plans.");

        void Visit(byte[] decisions, int next)
        {
            if (next == decisions.Length)
            {
                plans++;
                bool valid = Array.TrueForAll(decisions, d => d is 1 or 2);
                for (int step = -1; step <= decisions.Length; step++)
                {
                    bool expected = valid && step >= 0 && step < decisions.Length && decisions[step] == 1;
                    Check(decisions, step, expected);
                }

                return;
            }

            ReadOnlySpan<byte> codes = [0, 1, 2, 3, 255];
            foreach (byte code in codes)
            {
                decisions[next] = code;
                Visit(decisions, next + 1);
            }
        }
    }

    private static void Check(ReadOnlySpan<byte> decisions, int step, bool expected)
    {
        if (ApprovalBatch.CanRun(decisions, step) != expected)
        {
            throw new InvalidOperationException($"Unexpected result for plan {Convert.ToHexString(decisions)}, step {step}.");
        }
    }
}
