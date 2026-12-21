using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Threading;
using static Zephyr.ProofChecking.BooleanCircuit;

namespace Zephyr.ProofChecking;

/// <summary>
/// Strict reader for the SMT-LIB fragment written by Zephyr. An unrecognized
/// command, operation, sort or binding is an error, never a fresh input.
/// </summary>
internal sealed partial class FormulaReader
{
    private readonly string _source;
    private readonly BooleanCircuit _circuit;
    private readonly BitVectors _vectors;
    private readonly bool _reuseLowWords;
    private Dictionary<string, Term> _environment = new(StringComparer.Ordinal);
    private int _cursor;
    private int _tokens;
    private int _frames;
    private string? _next;

    private readonly record struct Term(int[]? Data, bool IsBoolean = false, ArrayValue? Array = null, int[]? Low = null)
    {
        public static Term Boolean(int literal) => new([literal], true);
        public int[] Bits => Data ?? throw new CertificateException("Expected a scalar, found an array.");
        public int Sort => IsBoolean ? 0 : Bits.Length;
        public int Condition => IsBoolean ? Bits[0] : throw new CertificateException("Expected a Boolean expression.");
        public int[] Vector => !IsBoolean ? Bits : throw new CertificateException("Expected a bit vector.");
    }

    private FormulaReader(string source, CancellationToken token, bool reuseLowWords)
    {
        _source = source;
        _reuseLowWords = reuseLowWords;
        _circuit = new BooleanCircuit(token);
        _vectors = new BitVectors(_circuit);
    }

    internal BooleanCircuit Circuit => _circuit;
    internal bool ReusedLowWord { get; private set; }

    internal static BooleanCircuit Parse(string source, CancellationToken token = default, bool forRefutation = false) =>
        ReadQuery(source, token, forRefutation, reuseLowWords: true).Circuit;

    internal static FormulaReader ReadQuery(string source, CancellationToken token, bool forRefutation, bool reuseLowWords)
    {
        var reader = new FormulaReader(source, token, reuseLowWords) { _forRefutation = forRefutation };
        reader.ReadFormula();
        return reader;
    }

    private void ReadFormula()
    {
        while (true)
        {
            Expect("(");
            string command = Read();
            if (command == "assert")
            {
                int assertion = Expression().Condition;
                Expect(")");
                Require(Peek() == null, "Expected one assertion at the end of the query.");
                if (_model == null)
                {
                    _circuit.Assert(assertion);
                    InstantiateUniversals();
                }
                else
                {
                    AssertCounterexample(assertion);
                }

                return;
            }

            Require(command == "declare-fun", $"Unsupported SMT-LIB command '{command}'.");
            Declare();
        }
    }

    // Evaluating an observation can enter another lambda or array
    // choice. Bound the complete dynamic stack across all transitions.
    private void EnterFrame() => Require(++_frames <= 192, "Certificate expression nesting limit exceeded.");

    private Term Expression()
    {
        EnterFrame();
        Term result = ReadExpression();
        _frames--;
        // Record only terms in the original formula, outside all binders.
        // An index such as length - 1 varies across candidate assignments.
        if (_binderDepth == 0 && _positions is { Count: < 8192 } && result is { Array: null, IsBoolean: false })
        {
            _positions.Add(result.Bits);
        }

        return result;
    }

    private Term ReadExpression()
    {
        string token = Read();
        if (token != "(")
        {
            return Atom(token);
        }

        string op = Read();
        Term value;
        if (op == "let")
        {
            value = Let();
        }
        else if (op is "lambda" or "forall")
        {
            value = Binder(op == "forall");
        }
        else if (op == "_")
        {
            string number = Read();
            int width = Width();
            Require(number.StartsWith("bv", StringComparison.Ordinal) && number.Length <= 42,
                "Invalid indexed numeral.");
            if (!BigInteger.TryParse(number.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out BigInteger bits) ||
                bits < 0 || bits >= BigInteger.One << width)
            {
                throw new CertificateException("Indexed numeral is outside the declared width.");
            }

            value = new Term(new int[width]);
            for (int i = 0; i < width; i++)
            {
                value.Bits[i] = bits.IsEven ? False : True;
                bits >>= 1;
            }
        }
        else if (op == "(")
        {
            value = Indexed();
        }
        else
        {
            var args = new List<Term>();
            while (Peek() != ")")
            {
                args.Add(Expression());
            }

            value = Apply(op, args);
        }

        Expect(")");
        return value;
    }

    private Term Let()
    {
        Expect("(");
        var values = new Dictionary<string, Term>(StringComparer.Ordinal);
        while (Peek() != ")")
        {
            Expect("(");
            string name = Identifier();
            // SMT-LIB bindings in one group are simultaneous.
            Require(!_functions.ContainsKey(name), "A let binding cannot shadow a function.");
            Require(values.TryAdd(name, Expression()), "Duplicate let binding.");
            Expect(")");
        }

        Require(values.Count != 0, "Expected a let binding.");
        Expect(")");
        var prior = new Dictionary<string, Term>(StringComparer.Ordinal);
        foreach ((string name, Term value) in values)
        {
            if (_environment.TryGetValue(name, out Term previous))
            {
                prior.Add(name, previous);
            }

            _environment[name] = value;
        }

        Term body = Expression();
        foreach (string name in values.Keys)
        {
            _environment.Remove(name);
        }

        foreach ((string name, Term value) in prior)
        {
            _environment.Add(name, value);
        }

        return body;
    }

    private Term Indexed()
    {
        if (Peek() == "as")
        {
            return ConstantArray();
        }

        Expect("_");
        string op = Read();
        int first = Index();
        int last = op == "extract" ? Index() : 0;
        Expect(")");
        Term operand = Expression();
        int[] term = operand.Vector;
        if (op == "extract")
        {
            Require(last <= first && first < term.Length, "Invalid bit-vector extraction.");
            // Restore arithmetic information only for the exact original
            // word. No carries are moved through a width change.
            if (_reuseLowWords && last == 0 && first + 1 == operand.Low?.Length)
            {
                ReusedLowWord = true;
                return new Term(operand.Low);
            }

            return new Term(term[last..(first + 1)]);
        }

        Require(op is "sign_extend" or "zero_extend" && term.Length + first <= BitVectors.MaxWidth,
            "Unsupported indexed bit-vector operation or width.");
        var extended = new int[term.Length + first];
        WordBits.Extend(term, extended, signed: op == "sign_extend");
        return new Term(extended, Low: term);
    }

    private Term Atom(string token)
    {
        if (token is "true" or "false")
        {
            return Term.Boolean(token == "true" ? True : False);
        }

        if (token.StartsWith("#x", StringComparison.Ordinal) || token.StartsWith("#b", StringComparison.Ordinal))
        {
            int step = token[1] == 'x' ? 4 : 1;
            int width = (token.Length - 2) * step;
            Require(width is > 0 and <= BitVectors.MaxWidth, "Invalid bit-vector literal width.");
            int[] bits = new int[width];
            int k = 0;
            for (int i = token.Length - 1; i >= 2; i--)
            {
                char ch = token[i];
                int digit = ch switch
                {
                    >= '0' and <= '9' => ch - '0',
                    >= 'a' and <= 'f' => ch - 'a' + 10,
                    >= 'A' and <= 'F' => ch - 'A' + 10,
                    _ => -1
                };
                Require(digit >= 0 && digit < (1 << step), "Invalid bit-vector literal digit.");
                for (int j = 0; j < step; j++)
                {
                    bits[k++] = (digit & (1 << j)) == 0 ? False : True;
                }
            }

            return new Term(bits);
        }

        string name = Name(token);
        return _environment.TryGetValue(name, out Term value)
            ? value : throw new CertificateException($"Unbound SMT-LIB name '{name}'.");
    }

    private int Index()
    {
        string token = Read();
        if (!int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int index) ||
            index > BitVectors.MaxWidth || token.Length > 1 && token[0] == '0')
        {
            throw new CertificateException("Invalid bit-vector size or index.");
        }

        return index;
    }

    private int Width()
    {
        int width = Index();
        Require(width > 0, "A bit vector must have positive width.");
        return width;
    }

    private string Identifier()
    {
        string name = Name(Read());
        Require(name is not ("=" or "=>" or "distinct" or "and" or "or" or "xor" or "not" or "ite" or
            "select" or "store" or "concat" or "Array" or "const" or "bvadd" or "bvneg" or "bvsub" or "bvmul" or
            "bvudiv" or "bvsdiv" or "bvurem" or "bvsrem" or "bvnot" or "bvand" or "bvor" or "bvxor" or "bvult" or
            "bvule" or "bvugt" or "bvuge" or "bvslt" or "bvsle" or "bvsgt" or "bvsge" or "bvshl" or "bvlshr" or "bvashr"),
            "Reserved operator name.");
        return name;
    }

    private static string Name(string token)
    {
        string name = token;
        if (token[0] == '|')
        {
            name = token[1..^1];
        }
        else
        {
            Require(!char.IsAsciiDigit(token[0]), "Invalid name.");
            foreach (char ch in token)
            {
                Require(char.IsAsciiLetterOrDigit(ch) || "~!@$%^&*_-+=<>.?/".Contains(ch), "Invalid symbol.");
            }
        }

        Require(name.Length != 0 && name is not ("true" or "false" or "let" or "_" or "as" or "!" or
            "exists" or "forall" or "match" or "par" or "lambda" or "Bool" or "BitVec"), "Invalid or reserved name.");
        return name;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new CertificateException(message);
        }
    }

    private void Expect(string expected) => Require(Read() == expected, $"Expected '{expected}'.");

    private string Read()
    {
        string token = Peek() ?? throw new CertificateException("Unexpected end of formula.");
        _next = null;
        return token;
    }

    private string? Peek()
    {
        if (_next != null)
        {
            return _next;
        }

        while (_cursor < _source.Length && _source[_cursor] is ' ' or '\t' or '\r' or '\n')
        {
            _cursor++;
        }

        if (_cursor == _source.Length)
        {
            return null;
        }

        Require(++_tokens <= 250_000, "Certificate formula token budget exceeded.");
        int start = _cursor;
        char ch = _source[_cursor++];
        if (ch == '|')
        {
            while (_cursor < _source.Length && _source[_cursor] != '|')
            {
                char part = _source[_cursor++];
                Require(part >= ' ' && part != '\\', "Invalid quoted symbol.");
            }

            Require(_cursor < _source.Length, "Unterminated quoted symbol.");
            _cursor++;
        }
        else if (ch is not ('(' or ')'))
        {
            while (_cursor < _source.Length && _source[_cursor] is not ('(' or ')' or ' ' or '\t' or '\r' or '\n'))
            {
                _cursor++;
            }
        }

        Require(_cursor - start <= 1024, "Certificate token length limit exceeded.");
        return _next = _source[start.._cursor];
    }
}
