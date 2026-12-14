using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RevitFlux.Core.Graphs;

/// <summary>
/// A small, safe math formula: numbers, variables, + - * / % ^, parentheses and a fixed set of
/// functions. No code runs; unknown names are variables. Example: "a * 2 + sin(rad(b))".
/// </summary>
public sealed class FluxExpression
{
    private static readonly Dictionary<string, Func<double[], double>> Functions = new Dictionary<string, Func<double[], double>>(StringComparer.OrdinalIgnoreCase)
    {
        ["sin"] = a => Math.Sin(a[0]), ["cos"] = a => Math.Cos(a[0]), ["tan"] = a => Math.Tan(a[0]),
        ["asin"] = a => Math.Asin(a[0]), ["acos"] = a => Math.Acos(a[0]), ["atan"] = a => Math.Atan(a[0]),
        ["atan2"] = a => Math.Atan2(a[0], a[1]),
        ["sqrt"] = a => Math.Sqrt(a[0]), ["abs"] = a => Math.Abs(a[0]),
        ["round"] = a => a.Length > 1 ? Math.Round(a[0], (int)a[1], MidpointRounding.AwayFromZero) : Math.Round(a[0], MidpointRounding.AwayFromZero),
        ["floor"] = a => Math.Floor(a[0]), ["ceil"] = a => Math.Ceiling(a[0]),
        ["min"] = a => a.Min(), ["max"] = a => a.Max(),
        ["pow"] = a => Math.Pow(a[0], a[1]), ["exp"] = a => Math.Exp(a[0]),
        ["ln"] = a => Math.Log(a[0]), ["log"] = a => Math.Log10(a[0]),
        ["rad"] = a => a[0] * Math.PI / 180, ["deg"] = a => a[0] * 180 / Math.PI,
        ["if"] = a => a[0] != 0 ? a[1] : a[2],
    };

    private static readonly Dictionary<string, int> Arity = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["atan2"] = 2, ["pow"] = 2, ["if"] = 3
    };

    private readonly Node _root;

    public string Text { get; }
    public IReadOnlyList<string> Variables { get; }

    private FluxExpression(string text, Node root, IReadOnlyList<string> variables)
    {
        Text = text;
        _root = root;
        Variables = variables;
    }

    public const int MaxLength = 2000;
    public const int MaxDepth = 64;

    /// <exception cref="FormatException">The formula is not valid; the message says where.</exception>
    public static FluxExpression Parse(string text)
    {
        // Parsing and evaluating recurse: a bounded formula cannot overflow Revit's stack.
        if ((text ?? "").Length > MaxLength) throw new FormatException($"The formula is longer than {MaxLength} characters");
        var parser = new Parser(text ?? "");
        var root = parser.ParseAll();
        return new FluxExpression(text ?? "", root, parser.Variables);
    }

    /// <summary>The variables of a formula in order of appearance, or null when it does not parse.</summary>
    public static List<string>? TryVariables(string? text)
    {
        try { return Parse(text ?? "").Variables.ToList(); }
        catch (FormatException) { return null; }
    }

    /// <exception cref="FormatException">A variable has no value.</exception>
    public double Evaluate(IReadOnlyDictionary<string, double> values) => _root.Eval(values);

    private abstract class Node
    {
        public abstract double Eval(IReadOnlyDictionary<string, double> v);
    }

    private sealed class Num : Node
    {
        private readonly double _value;
        public Num(double value) => _value = value;
        public override double Eval(IReadOnlyDictionary<string, double> v) => _value;
    }

    private sealed class Var : Node
    {
        private readonly string _name;
        public Var(string name) => _name = name;
        public override double Eval(IReadOnlyDictionary<string, double> v) =>
            v.TryGetValue(_name, out var x) ? x : throw new FormatException($"'{_name}' has no value");
    }

    private sealed class Unary : Node
    {
        private readonly Node _inner;
        public Unary(Node inner) => _inner = inner;
        public override double Eval(IReadOnlyDictionary<string, double> v) => -_inner.Eval(v);
    }

    private sealed class Binary : Node
    {
        private readonly char _op;
        private readonly Node _a, _b;
        public Binary(char op, Node a, Node b) { _op = op; _a = a; _b = b; }
        public override double Eval(IReadOnlyDictionary<string, double> v)
        {
            var a = _a.Eval(v);
            var b = _b.Eval(v);
            return _op switch
            {
                '+' => a + b,
                '-' => a - b,
                '*' => a * b,
                '/' => a / b,
                '%' => a % b,
                '^' => Math.Pow(a, b),
                '<' => a < b ? 1 : 0,
                '>' => a > b ? 1 : 0,
                _ => throw new FormatException($"Unknown operator {_op}")
            };
        }
    }

    private sealed class Call : Node
    {
        private readonly Func<double[], double> _fn;
        private readonly Node[] _args;
        public Call(Func<double[], double> fn, Node[] args) { _fn = fn; _args = args; }
        public override double Eval(IReadOnlyDictionary<string, double> v) => _fn(_args.Select(a => a.Eval(v)).ToArray());
    }

    private sealed class Parser
    {
        private readonly string _s;
        private int _i;
        public readonly List<string> Variables = new List<string>();

        public Parser(string s) => _s = s;

        public Node ParseAll()
        {
            Skip();
            if (_i >= _s.Length) throw new FormatException("The formula is empty");
            var node = Compare();
            Skip();
            if (_i < _s.Length) throw new FormatException($"Unexpected '{_s[_i]}' at {_i + 1}");
            return node;
        }

        private Node Compare()
        {
            var left = Sum();
            Skip();
            while (_i < _s.Length && (_s[_i] == '<' || _s[_i] == '>'))
            {
                var op = _s[_i++];
                left = new Binary(op, left, Sum());
                Skip();
            }
            return left;
        }

        private Node Sum()
        {
            var left = Product();
            Skip();
            while (_i < _s.Length && (_s[_i] == '+' || _s[_i] == '-'))
            {
                var op = _s[_i++];
                left = new Binary(op, left, Product());
                Skip();
            }
            return left;
        }

        private Node Product()
        {
            var left = Signed();
            Skip();
            while (_i < _s.Length && (_s[_i] == '*' || _s[_i] == '/' || _s[_i] == '%'))
            {
                var op = _s[_i++];
                left = new Binary(op, left, Signed());
                Skip();
            }
            return left;
        }

        private int _depth;

        private Node Signed()
        {
            if (++_depth > MaxDepth) throw new FormatException($"The formula nests deeper than {MaxDepth} levels");
            try
            {
                Skip();
                if (_i < _s.Length && _s[_i] == '-') { _i++; return new Unary(Signed()); }
                if (_i < _s.Length && _s[_i] == '+') { _i++; return Signed(); }
                return Power();
            }
            finally { _depth--; }
        }

        /// <summary>Binds tighter than a sign: -2^2 is -4, 2^-1 is 0.5.</summary>
        private Node Power()
        {
            var left = Atom();
            Skip();
            if (_i < _s.Length && _s[_i] == '^')
            {
                _i++;
                return new Binary('^', left, Signed());
            }
            return left;
        }

        private Node Atom()
        {
            Skip();
            if (_i >= _s.Length) throw new FormatException("The formula ends too early");
            var c = _s[_i];
            if (c == '(')
            {
                _i++;
                var inner = Compare();
                Expect(')');
                return inner;
            }
            if (char.IsDigit(c) || c == '.')
            {
                var start = _i;
                while (_i < _s.Length && (char.IsDigit(_s[_i]) || _s[_i] == '.')) _i++;
                if (_i < _s.Length && (_s[_i] == 'e' || _s[_i] == 'E') && _i + 1 < _s.Length
                    && (char.IsDigit(_s[_i + 1]) || ((_s[_i + 1] == '-' || _s[_i + 1] == '+') && _i + 2 < _s.Length && char.IsDigit(_s[_i + 2]))))
                {
                    _i += 2;
                    while (_i < _s.Length && char.IsDigit(_s[_i])) _i++;
                }
                var token = _s.Substring(start, _i - start);
                if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                    throw new FormatException($"'{token}' is not a number");
                return new Num(number);
            }
            if (char.IsLetter(c) || c == '_')
            {
                var start = _i;
                while (_i < _s.Length && (char.IsLetterOrDigit(_s[_i]) || _s[_i] == '_')) _i++;
                var name = _s.Substring(start, _i - start);
                Skip();
                if (_i < _s.Length && _s[_i] == '(')
                {
                    if (!Functions.TryGetValue(name, out var fn)) throw new FormatException($"Unknown function '{name}'");
                    _i++;
                    var args = new List<Node>();
                    Skip();
                    if (_i < _s.Length && _s[_i] != ')')
                    {
                        args.Add(Compare());
                        Skip();
                        while (_i < _s.Length && _s[_i] == ',')
                        {
                            _i++;
                            args.Add(Compare());
                            Skip();
                        }
                    }
                    Expect(')');
                    var need = Arity.TryGetValue(name, out var n) ? n : name.Equals("min", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("max", StringComparison.OrdinalIgnoreCase) || name.Equals("round", StringComparison.OrdinalIgnoreCase) ? -1 : 1;
                    if (need > 0 && args.Count != need) throw new FormatException($"{name} takes {need} value{(need == 1 ? "" : "s")}");
                    if (need < 0 && args.Count == 0) throw new FormatException($"{name} needs a value");
                    return new Call(fn, args.ToArray());
                }
                if (name.Equals("pi", StringComparison.OrdinalIgnoreCase)) return new Num(Math.PI);
                if (!Variables.Contains(name)) Variables.Add(name);
                return new Var(name);
            }
            throw new FormatException($"Unexpected '{c}' at {_i + 1}");
        }

        private void Expect(char c)
        {
            Skip();
            if (_i >= _s.Length || _s[_i] != c) throw new FormatException($"Missing '{c}'");
            _i++;
        }

        private void Skip()
        {
            while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++;
        }
    }
}
