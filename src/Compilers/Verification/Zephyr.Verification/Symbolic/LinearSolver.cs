using System;
using System.Threading;
using Microsoft.Z3;

namespace Zephyr.Verification;

/// <summary>
/// Try the bounded integer overapproximation before bit-vector search.
/// Only an unsatisfiable relaxation proves the original formula impossible.
/// </summary>
internal sealed class LinearSolver(Context context, int timeoutMilliseconds, CancellationToken token) : IDisposable
{
    private Solver? _solver;

    internal bool Refute(BoolExpr assertion)
    {
        if (LinearArithmetic.Encode(assertion) is not { } reduced)
        {
            return false;
        }

        if (_solver == null)
        {
            _solver = context.MkSolver();
            using Params parameters = context.MkParams();
            parameters.Add("timeout", (uint)Math.Min(100, timeoutMilliseconds));
            _solver.Parameters = parameters;
        }

        _solver.Push();
        try
        {
            _solver.Assert(reduced);
            Status status = _solver.Check();
            token.ThrowIfCancellationRequested();
            return status == Status.UNSATISFIABLE;
        }
        finally
        {
            _solver.Pop();
        }
    }

    public void Dispose() => _solver?.Dispose();
}
