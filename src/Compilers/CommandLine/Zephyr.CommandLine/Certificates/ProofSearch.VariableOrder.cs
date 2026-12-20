namespace Zephyr.CommandLine;

internal sealed partial class ProofSearch
{
    // An indexed binary heap avoids scanning the full circuit at every
    // decision. Assigned variables are removed lazily once they reach the
    // root. Backjumping restores them at their current activity.
    private sealed class VariableOrder
    {
        private readonly int[] _heap;
        private readonly int[] _position;
        private readonly double[] _activity;
        private readonly bool _outputsFirst;
        private double _increment = 1;
        private int _count;

        internal VariableOrder(int variables, bool outputsFirst)
        {
            _outputsFirst = outputsFirst;
            _count = variables;
            _heap = new int[variables + 1];
            _position = new int[variables + 1];
            _activity = new double[variables + 1];
            for (int i = 1; i <= variables; i++)
            {
                Place(i, outputsFirst ? variables - i + 1 : i);
            }
        }

        internal int Choose(int[] values)
        {
            while (_count > 0)
            {
                int variable = _heap[1];
                if (values[variable] == 0)
                {
                    return variable;
                }

                _position[variable] = 0;
                int tail = _heap[_count--];
                if (_count == 0)
                {
                    break;
                }

                int index = 1;
                while (index * 2 <= _count)
                {
                    int child = index * 2;
                    if (child < _count && Earlier(_heap[child + 1], _heap[child]))
                    {
                        child++;
                    }

                    if (Earlier(tail, _heap[child]))
                    {
                        break;
                    }

                    Place(index, _heap[child]);
                    index = child;
                }

                Place(index, tail);
            }

            return 0;
        }

        internal void Restore(int variable)
        {
            if (_position[variable] == 0)
            {
                Promote(variable, ++_count);
            }
        }

        internal void Bump(int variable)
        {
            _activity[variable] += _increment;
            if (_position[variable] != 0)
            {
                Promote(variable, _position[variable]);
            }
        }

        internal void Decay()
        {
            _increment *= 1.05;
            if (_increment > 1e80)
            {
                for (int i = 1; i < _activity.Length; i++)
                {
                    _activity[i] *= 1e-80;
                }

                _increment *= 1e-80;
            }
        }

        private bool Earlier(int a, int b) =>
            _activity[a] > _activity[b] || _activity[a] == _activity[b] && (_outputsFirst ? a > b : a < b);

        private void Promote(int variable, int index)
        {
            while (index > 1 && Earlier(variable, _heap[index / 2]))
            {
                Place(index, _heap[index / 2]);
                index /= 2;
            }

            Place(index, variable);
        }

        private void Place(int index, int variable)
        {
            _heap[index] = variable;
            _position[variable] = index;
        }
    }
}
