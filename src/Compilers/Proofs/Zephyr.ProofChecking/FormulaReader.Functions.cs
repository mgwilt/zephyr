using System;
using System.Collections.Generic;
using static Zephyr.ProofChecking.BooleanCircuit;

namespace Zephyr.ProofChecking;

internal sealed partial class FormulaReader
{
    // Scalar sorts use width zero for Boolean and a positive width for
    // bit vectors. An array result adds the index as a final argument.
    private sealed record Function(int[] Parameters, int Result, int? Index)
    {
        internal List<(Term[] Inputs, Term Value)> Uses { get; } = [];
        internal Term? Default { get; set; }
    }

    private sealed record Store(Term Index, Term Data, Store? Previous);
    private sealed record ArrayChoice(int Condition, ArrayValue Yes, ArrayValue No);
    private sealed record ArrayValue(int Index, int Element, Function? Source, Term[] Arguments,
        Term Default = default, Store? Stores = null, Body? Lambda = null, ArrayChoice? Choice = null);

    private readonly Dictionary<string, Function> _functions = new(StringComparer.Ordinal);

    private void Declare()
    {
        string name = Identifier();
        Require(!_functions.ContainsKey(name) && !_environment.ContainsKey(name), "Duplicate input name.");
        var arguments = new List<int>();
        Expect("(");
        while (Peek() != ")")
        {
            Require(arguments.Count < 128, "Function arity limit exceeded.");
            arguments.Add(ScalarSort());
        }

        Expect(")");
        int? index = null;
        int result;
        if (Peek() == "(")
        {
            Read();
            if (Peek() == "Array")
            {
                (index, result) = ArraySort();
            }
            else
            {
                result = VectorSort();
            }
        }
        else
        {
            Expect("Bool");
            result = 0;
        }

        Expect(")");
        var function = new Function([.. arguments], result, index);
        if (_model != null)
        {
            Interpret(function);
        }

        _symbols?.Add(function);
        if (arguments.Count > 0)
        {
            _functions.Add(name, function);
        }
        else
        {
            _environment.Add(name, ApplyFunction(function, []));
        }
    }

    private int ScalarSort()
    {
        if (Peek() == "Bool")
        {
            Read();
            return 0;
        }

        Expect("(");
        return VectorSort();
    }

    private int VectorSort()
    {
        Expect("_");
        Expect("BitVec");
        int width = Width();
        Expect(")");
        return width;
    }

    private (int Index, int Element) ArraySort()
    {
        Expect("Array");
        int index = ScalarSort();
        int element = ScalarSort();
        Expect(")");
        return (index, element);
    }

    private Term ConstantArray()
    {
        Expect("as");
        Expect("const");
        Expect("(");
        (int index, int element) = ArraySort();
        Expect(")");
        Term value = Expression();
        Require(value.Sort == element, "Wrong constant array element type.");
        return new Term(null, Array: new ArrayValue(index, element, null, [], value));
    }

    private Term ApplyFunction(Function function, List<Term> arguments)
    {
        Require(arguments.Count == function.Parameters.Length, "Incorrect function arity.");
        for (int i = 0; i < arguments.Count; i++)
        {
            Require(arguments[i].Sort == function.Parameters[i], "Incorrect function argument sort.");
        }

        if (function.Index is int index)
        {
            return new Term(null, Array: new ArrayValue(index, function.Result, function, [.. arguments]));
        }

        return Lookup(function, [.. arguments]);
    }

    private Term ReadElement(ArrayValue array, Term index, Dictionary<ArrayValue, Term>? observed = null)
    {
        Require(array.Index == index.Sort, "Invalid array index sort.");
        if (observed != null && observed.TryGetValue(array, out Term prior))
        {
            return prior;
        }

        Term value;
        if (array.Choice is { } choice)
        {
            // Read both alternatives at this one index, then apply any
            // later stores. A let can reuse either branch arbitrarily many
            // times. Share observations within this select only.
            EnterFrame();
            observed ??= new(ReferenceEqualityComparer.Instance);
            Term yes = ReadElement(choice.Yes, index, observed);
            Term no = ReadElement(choice.No, index, observed);
            value = new Term(_vectors.Select(choice.Condition, yes.Bits, no.Bits), yes.IsBoolean);
            _frames--;
        }
        else
        {
            value = array.Lambda != null ? Evaluate(array.Lambda, index) :
                array.Source == null ? array.Default : Lookup(array.Source, [.. array.Arguments, index]);
        }

        var writes = new Stack<Store>();
        for (Store? store = array.Stores; store != null; store = store.Previous)
        {
            writes.Push(store);
        }

        // Replay the stores oldest first so the last matching write wins.
        while (writes.TryPop(out Store? write))
        {
            int match = Equal(index.Bits, write.Index.Bits);
            value = new Term(_vectors.Select(match, write.Data.Bits, value.Bits), value.IsBoolean);
        }

        observed?.Add(array, value);
        return value;
    }

    // Ackermann reduction. For every pair of applications of this symbol,
    // equal arguments imply equal results. The finite graph then extends
    // to a function by choosing any value on each unobserved input.
    private Term Lookup(Function function, Term[] arguments)
    {
        var matches = new List<(int Condition, Term Value)>();
        foreach ((Term[] inputs, Term prior) in function.Uses)
        {
            int equal = True;
            for (int i = 0; i < inputs.Length && equal != False; i++)
            {
                equal = _circuit.And(equal, Equal(inputs[i].Bits, arguments[i].Bits));
            }

            if (equal == True)
            {
                return prior;
            }

            if (equal != False)
            {
                matches.Add((equal, prior));
            }
        }

        if (function.Default is { } fallback)
        {
            // The graph supplies the result at every input, including
            // ones the search that produced the model never observed.
            foreach ((int equal, Term prior) in matches)
            {
                fallback = new Term(_vectors.Select(equal, prior.Bits, fallback.Bits), prior.IsBoolean);
            }

            return fallback;
        }

        Term value = function.Result == 0 ? Term.Boolean(_circuit.Variable()) : new Term(_vectors.Input(function.Result));
        foreach ((int equal, Term prior) in matches)
        {
            _circuit.Assert(_circuit.Or(-equal, _vectors.Same(prior.Bits, value.Bits)));
        }

        function.Uses.Add((arguments, value));
        return value;
    }
}
