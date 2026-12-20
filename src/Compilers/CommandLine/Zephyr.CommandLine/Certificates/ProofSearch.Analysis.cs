using System;
using System.Collections.Generic;
using Zephyr.ProofChecking;

namespace Zephyr.CommandLine;

internal sealed partial class ProofSearch
{
    // A level-zero fact survives every backjump. Derive its unit clause
    // once so later conflicts can name it without repeating the entire
    // chain of implications. Reasons precede their consequences on the
    // trail. Trimming removes any units the final proof does not use.
    private void ProveUnits()
    {
        while (_proved < _trail.Count)
        {
            int literal = _trail[_proved++];
            int variable = Math.Abs(literal);
            int reason = _reasons[variable];
            int[] clause = _clauses[reason];
            if (clause.Length == 1)
            {
                continue;
            }

            int[] line = new int[clause.Length + 2];
            line[0] = literal;
            int index = 2;
            foreach (int other in clause)
            {
                if (other != literal)
                {
                    line[index++] = _reasons[Math.Abs(other)];
                }
            }

            line[index] = reason;
            _steps.Add(line);
            _words += line.Length;
            _reasons[variable] = Install([literal]);
        }
    }

    // Resolve backwards from a conflict to the first unique implication
    // point. Keep the earlier decisions as literals in the learned clause.
    // Resolve level-zero facts back to proved units or original reasons
    // so the checker need not inherit any of the solver's trail.
    private int[] Analyze(int conflict)
    {
        int level = _decisions.Count;
        var learned = new List<int>();
        if (level != 0)
        {
            learned.Add(0);
        }

        int stamp = _steps.Count + 1;
        var hints = new List<int>();
        var units = new List<int>();
        int open = 0;
        Visit(conflict, pivot: 0);
        int first = level == 0 ? 0 : _decisions[^1];
        for (int i = _trail.Count - 1; i >= first; i--)
        {
            int variable = Math.Abs(_trail[i]);
            if (_seen[variable] != stamp)
            {
                continue;
            }

            if (level != 0 && --open == 0)
            {
                learned[0] = -_trail[i];
                break;
            }

            Visit(_reasons[variable], variable);
        }

        if (open != 0 || level > 0 && learned[0] == 0)
        {
            throw new CertificateException("The search could not explain a conflict.");
        }

        // The second watched literal picks the backjump level.
        for (int i = 2; i < learned.Count; i++)
        {
            if (_levels[Math.Abs(learned[i])] > _levels[Math.Abs(learned[1])])
            {
                (learned[1], learned[i]) = (learned[i], learned[1]);
            }
        }

        hints.Reverse();
        _steps.Add([.. learned, 0, .. units, .. hints]);
        _words += _steps[^1].Length;
        _order.Decay();

        return [.. learned];

        void Visit(int id, int pivot)
        {
            if (id == 0)
            {
                throw new CertificateException("Missing implication reason.");
            }

            hints.Add(id);
            foreach (int literal in _clauses[id])
            {
                int variable = Math.Abs(literal);
                if (variable == pivot || _seen[variable] == stamp)
                {
                    continue;
                }

                _seen[variable] = stamp;
                if (_levels[variable] == 0)
                {
                    if (level != 0)
                    {
                        units.Add(_reasons[variable]);
                    }

                    continue;
                }

                _order.Bump(variable);
                if (_levels[variable] == level)
                {
                    open++;
                }
                else
                {
                    learned.Add(literal);
                }
            }
        }
    }
}
