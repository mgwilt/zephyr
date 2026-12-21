using System;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Z3;
using Zephyr.Verification;

namespace Zephyr.CommandLine;

internal static class SolverReplay
{
    private readonly record struct Query(string Method, int Number, ProofObligation Obligation);

    public static string? Run(ImmutableArray<MethodVerification> methods, int jobs, int timeout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Query[] work = methods.SelectMany(method => method.Obligations.Select((item, index) =>
            new Query(method.Method, index + 1, item))).ToArray();
        if (jobs == 1 || work.Length < 2)
        {
            foreach (Query query in work)
            {
                if (Check(query, timeout, token) is { } failure)
                {
                    return failure;
                }
            }

            token.ThrowIfCancellationRequested();
            return null;
        }

        // A single method can dominate an archive. Schedule individual
        // obligations in declaration order, preserving the first failure
        // even if a later query finishes sooner.
        var options = new ParallelOptions
        {
            CancellationToken = token,
            MaxDegreeOfParallelism = Math.Min(jobs, work.Length),
            TaskScheduler = TaskScheduler.Default
        };
        var failures = new (string? Reason, ExceptionDispatchInfo? Error)[work.Length];
        ParallelLoopResult result = Parallel.For(0, work.Length, options, (i, state) =>
        {
            try
            {
                string? reason = Check(work[i], timeout, token);
                if (reason == null)
                {
                    return;
                }

                failures[i].Reason = reason;
            }
            catch (Z3Exception error)
            {
                // Preserve the CLI's tooling-error path for a solver
                // exception, including failures during formula parsing.
                failures[i].Error = ExceptionDispatchInfo.Capture(error);
            }

            state.Break();
        });

        token.ThrowIfCancellationRequested();
        if (result.LowestBreakIteration is not { } first)
        {
            return null;
        }

        failures[first].Error?.Throw();
        return failures[first].Reason;
    }

    private static string? Check(Query query, int timeout, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            return Solve(query, timeout, token);
        }
        catch (Z3Exception) when (token.IsCancellationRequested)
        {
            // Interrupt can surface while parsing or simplifying, before
            // the solver has a chance to return UNKNOWN.
            throw new OperationCanceledException(token);
        }
    }

    private static string? Solve(Query query, int timeout, CancellationToken token)
    {
        // Even a fresh solver shares AST identifiers with earlier queries
        // in its context. Use a new context for each obligation so search
        // order is independent of earlier queries and worker scheduling.
        using var context = new Context();
        using CancellationTokenRegistration registration = token.Register(context.Interrupt);
        ProofObligation obligation = query.Obligation;
        BoolExpr[] assertions = context.ParseSMTLIB2String(obligation.Query!);

        // Recreate the bounded arithmetic relaxation from the archived
        // query. Invariant steps and exit comparisons need simplification
        // to expose the array reads beneath a region update. Only UNSAT
        // transfers. A model or an inconclusive result needs the full query.
        bool region = obligation.Kind == "ZPH2009" ||
            obligation is { Kind: "ZPH4002", Layer: "comparison" };
        if ((region || obligation.Kind == "ZPH2001") && assertions is [BoolExpr assertion])
        {
            long start = Stopwatch.GetTimestamp();
            using var linear = new LinearSolver(context, timeout, token);
            if (linear.Refute(region ? (BoolExpr)assertion.Simplify() : assertion))
            {
                return null;
            }

            timeout = Math.Max(1, timeout - (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }

        using Params parameters = context.MkParams();
        parameters.Add("timeout", (uint)timeout);
        using Solver solver = context.MkSolver();
        solver.Parameters = parameters;
        foreach (BoolExpr fact in assertions)
        {
            solver.Assert((BoolExpr)fact.Simplify());
        }

        Status expected = obligation.Kind == "domain" ? Status.SATISFIABLE : Status.UNSATISFIABLE;
        Status actual = solver.Check();
        token.ThrowIfCancellationRequested();
        if (actual == expected)
        {
            return null;
        }

        string reason = actual == Status.UNKNOWN ? solver.ReasonUnknown : actual.ToString();
        return $"Fresh solver replay failed for obligation {query.Number} of {query.Method} at line " +
            $"{obligation.Location.Line} ({obligation.Layer}, {obligation.Kind}, {reason}). {obligation.Description}";
    }
}
