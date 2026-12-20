using System;
using System.Collections.Generic;

namespace Zephyr.CommandLine;

internal sealed partial class ProofSearch
{
    // Search may have learned many facts on branches that did not
    // contribute to the refutation. Start from the empty clause and
    // retain exactly the derivations named in its transitive hint set.
    private int[][] Trim(int originalClauses)
    {
        int first = originalClauses + 1;
        int[] ids = new int[_steps.Count];
        ids[^1] = 1;
        for (int i = _steps.Count - 1; i >= 0; i--)
        {
            if (ids[i] == 0)
            {
                continue;
            }

            int[] step = _steps[i];
            foreach (int hint in step.AsSpan(Array.IndexOf(step, 0) + 1))
            {
                if (hint >= first)
                {
                    ids[hint - first] = 1;
                }
            }
        }

        var retained = new List<int[]>();
        for (int i = 0; i < _steps.Count; i++)
        {
            if (ids[i] == 0)
            {
                continue;
            }

            int[] step = _steps[i];
            ids[i] = first + retained.Count;
            for (int j = Array.IndexOf(step, 0) + 1; j < step.Length; j++)
            {
                if (step[j] >= first)
                {
                    step[j] = ids[step[j] - first];
                }
            }

            retained.Add(step);
        }

        return [.. retained];
    }
}
