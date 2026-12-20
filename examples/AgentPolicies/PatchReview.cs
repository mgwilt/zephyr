using Zephyr;
using static Zephyr.Contract;

namespace AgentPolicies;

public static class PatchReview
{
    // An ordinary C# project can adopt verification without dialect syntax.
    [Verified, Total, NoAlloc, Pure]
    public static bool CanAutoMerge(int changedLines, int limit, bool checksPassed,
        bool touchesProtectedPaths, bool contractsChanged)
    {
        Requires(changedLines >= 0 && limit >= 0);
        Ensures(!Result<bool>() || checksPassed);
        Ensures(!Result<bool>() || !touchesProtectedPaths && !contractsChanged);
        Ensures(Result<bool>() ==
            (checksPassed && changedLines <= limit && !contractsChanged && !touchesProtectedPaths));

        if (!checksPassed || touchesProtectedPaths || contractsChanged)
        {
            return false;
        }

        return changedLines <= limit;
    }
}
