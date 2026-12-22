using System.Globalization;
using System.Text.RegularExpressions;

namespace Upstream;

public sealed class ODataException(string message) : Exception(message);

/// <summary>
/// Compiles OData v2 and v4 filter and order expressions into row delegates, with types checked before the first row is read
/// </summary>
public sealed partial class ODataExpression
{
    private const int MaxDepth = 100;

    // a null Type is the null literal
    private readonly record struct Node(Type? Type, Func<object?[], object?> Eval)
    {
        public bool IsNumber => Type == typeof(long) || Type == typeof(decimal);
    }

    private enum Kind { Literal, Text, Name, Symbol, End }

    private readonly record struct Token(Kind Kind, string Text, object? Value = null);

    [GeneratedRegex(@"\G\s*(?:(?<typed>guid|datetimeoffset|datetime)'(?<inner>[^']*)'|'(?<text>(?:[^']|'')*)'|(?<guid>[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})|(?<date>\d{4}-\d\d-\d\d(?:T\d\d:\d\d(?::\d\d(?:\.\d+)?)?(?:Z|[+-]\d\d:\d\d)?)?)|(?<number>\d+(?:\.\d+)?(?:e[+-]?\d+)?)(?<suffix>[lmdf])?(?!\w)|(?<name>[a-z_]\w*)|(?<symbol>[(),-]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    private readonly List<Token> _tokens;
    private readonly EntitySet _set;
    private int _position;
    private int _depth;

    private ODataExpression(string text, EntitySet set)
    {
        _tokens = Tokenize(text);
        _set = set;
    }

    public static Func<object?[], bool> Filter(string text, EntitySet set)
    {
        var parser = new ODataExpression(text, set);
        var node = parser.Boolean(parser.ParseOr(), "$filter");
        parser.ExpectEnd();
        return row => node.Eval(row) is true;
    }

    public static List<(Func<object?[], object?> Key, bool Descending)> OrderBy(string text, EntitySet set)
    {
        var parser = new ODataExpression(text, set);
        var keys = new List<(Func<object?[], object?>, bool)>();
        do
        {
            var node = parser.ParseOr();
            var descending = parser.TakeName("desc");
            if (!descending)
                parser.TakeName("asc");
            keys.Add((node.Eval, descending));
        } while (parser.TakeSymbol(","));
        parser.ExpectEnd();
        return keys;
    }

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        text = text.TrimEnd();
        for (var at = 0; at < text.Length;)
        {
            var match = TokenPattern().Match(text, at);
            if (!match.Success)
                throw new ODataException($"Syntax error at position {at}.");
            at += match.Length;
            tokens.Add(ToToken(match));
        }
        tokens.Add(new Token(Kind.End, "end of expression"));
        return tokens;
    }

    private static Token ToToken(Match match)
    {
        var groups = match.Groups;
        var raw = match.Value.Trim();
        if (groups["text"].Success)
            return new Token(Kind.Text, raw, groups["text"].Value.Replace("''", "'"));
        if (groups["guid"].Success)
            return new Token(Kind.Literal, raw, Guid.Parse(groups["guid"].Value));
        if (groups["date"].Success)
            return new Token(Kind.Literal, raw, ParseDate(raw));
        if (groups["typed"].Success)
        {
            var inner = groups["inner"].Value;
            if (!groups["typed"].Value.Equals("guid", StringComparison.OrdinalIgnoreCase))
                return new Token(Kind.Literal, raw, ParseDate(inner));
            return Guid.TryParse(inner, out var guid) ? new Token(Kind.Literal, raw, guid) : throw new ODataException($"Invalid guid literal {raw}.");
        }
        if (groups["number"].Success)
        {
            var number = groups["number"].Value;
            if (!groups["suffix"].Success || groups["suffix"].Value is "l" or "L")
                if (long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var integer))
                    return new Token(Kind.Literal, raw, integer);
            return decimal.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? new Token(Kind.Literal, raw, value)
                : throw new ODataException($"Number {raw} is out of range.");
        }
        return groups["name"].Success ? new Token(Kind.Name, raw) : new Token(Kind.Symbol, raw);
    }

    internal static DateTime ParseDate(string text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
            ? date
            : throw new ODataException($"Invalid date '{text}'.");

    private Token Peek => _tokens[_position];

    private bool TakeName(string name)
    {
        if (Peek.Kind != Kind.Name || Peek.Text != name)
            return false;
        _position++;
        return true;
    }

    private bool TakeSymbol(string symbol)
    {
        if (Peek.Kind != Kind.Symbol || Peek.Text != symbol)
            return false;
        _position++;
        return true;
    }

    private void Expect(string symbol)
    {
        if (!TakeSymbol(symbol))
            throw new ODataException($"Expected '{symbol}' but found {Peek.Text}.");
    }

    private void ExpectEnd()
    {
        if (Peek.Kind != Kind.End)
            throw new ODataException($"Unexpected {Peek.Text}.");
    }

    private Node Boolean(Node node, string usage) =>
        node.Type is null || node.Type == typeof(bool) ? node : throw new ODataException($"{usage} requires a boolean operand.");

    private Node ParseOr()
    {
        if (++_depth > MaxDepth)
            throw new ODataException($"The expression exceeds {MaxDepth} nested levels.");
        var left = ParseAnd();
        while (TakeName("or"))
        {
            var (a, b) = (Boolean(left, "or").Eval, Boolean(ParseAnd(), "or").Eval);
            left = new Node(typeof(bool), row => (bool?)a(row) is var value && value is true ? true : value | (bool?)b(row));
        }
        _depth--;
        return left;
    }

    private Node ParseAnd()
    {
        var left = ParseEquality();
        while (TakeName("and"))
        {
            var (a, b) = (Boolean(left, "and").Eval, Boolean(ParseEquality(), "and").Eval);
            left = new Node(typeof(bool), row => (bool?)a(row) is var value && value is false ? false : value & (bool?)b(row));
        }
        return left;
    }

    private Node ParseEquality()
    {
        var left = ParseRelational();
        while (true)
        {
            if (TakeName("eq"))
                left = Equality(left, ParseRelational(), true);
            else if (TakeName("ne"))
                left = Equality(left, ParseRelational(), false);
            else
                return left;
        }
    }

    private static Node Equality(Node left, Node right, bool equal)
    {
        RequireComparable(left, right);
        return new Node(typeof(bool), row => (Compare(left.Eval(row), right.Eval(row)) == 0) == equal);
    }

    private Node ParseRelational()
    {
        var left = ParseAdditive();
        while (true)
        {
            if (TakeName("gt")) left = Relation(left, ParseAdditive(), c => c > 0);
            else if (TakeName("ge")) left = Relation(left, ParseAdditive(), c => c >= 0);
            else if (TakeName("lt")) left = Relation(left, ParseAdditive(), c => c < 0);
            else if (TakeName("le")) left = Relation(left, ParseAdditive(), c => c <= 0);
            else if (TakeName("in")) left = In(left);
            else return left;
        }
    }

    private static Node Relation(Node left, Node right, Func<int, bool> test)
    {
        RequireComparable(left, right);
        return new Node(typeof(bool), row => left.Eval(row) is { } a && right.Eval(row) is { } b && test(Compare(a, b)));
    }

    private Node In(Node left)
    {
        var items = new List<Func<object?[], object?>>();
        Expect("(");
        do
        {
            var item = ParseOr();
            RequireComparable(left, item);
            items.Add(item.Eval);
        } while (TakeSymbol(","));
        Expect(")");
        return new Node(typeof(bool), row =>
        {
            var value = left.Eval(row);
            return items.Exists(item => Compare(value, item(row)) == 0);
        });
    }

    private static void RequireComparable(Node left, Node right)
    {
        if (left.Type is not null && right.Type is not null && left.Type != right.Type && !(left.IsNumber && right.IsNumber))
            throw new ODataException($"Cannot compare {NameOf(left)} with {NameOf(right)}.");
    }

    private static string NameOf(Node node) => EdmType.NameOf(node.Type);

    /// <summary>
    /// Compares two values with null first, and strings without case as in the default SQL Server collation
    /// </summary>
    public static int Compare(object? left, object? right) => (left, right) switch
    {
        (null, null) => 0,
        (null, _) => -1,
        (_, null) => 1,
        (string a, string b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase),
        (long a, decimal b) => ((decimal)a).CompareTo(b),
        (decimal a, long b) => a.CompareTo((decimal)b),
        _ => Comparer<object>.Default.Compare(left, right)
    };

    private Node ParseAdditive()
    {
        var left = ParseMultiplicative();
        while (true)
        {
            if (TakeName("add")) left = Arithmetic(left, ParseMultiplicative(), (a, b) => checked(a + b), (a, b) => a + b);
            else if (TakeName("sub")) left = Arithmetic(left, ParseMultiplicative(), (a, b) => checked(a - b), (a, b) => a - b);
            else return left;
        }
    }

    private Node ParseMultiplicative()
    {
        var left = ParseUnary();
        while (true)
        {
            if (TakeName("mul")) left = Arithmetic(left, ParseUnary(), (a, b) => checked(a * b), (a, b) => a * b);
            else if (TakeName("div")) left = Arithmetic(left, ParseUnary(), (a, b) => a / b, (a, b) => a / b);
            else if (TakeName("mod")) left = Arithmetic(left, ParseUnary(), (a, b) => b == -1 ? 0 : a % b, (a, b) => a % b);
            else return left;
        }
    }

    private static Node Arithmetic(Node left, Node right, Func<long, long, long> integers, Func<decimal, decimal, decimal> decimals)
    {
        RequireNumber(left);
        RequireNumber(right);
        var type = left.Type == typeof(long) && right.Type == typeof(long) ? typeof(long) : typeof(decimal);
        return new Node(type, row => (left.Eval(row), right.Eval(row)) switch
        {
            (null, _) or (_, null) => null,
            (long a, long b) => integers(a, b),
            var (a, b) => decimals(Convert.ToDecimal(a), Convert.ToDecimal(b))
        });
    }

    private static void RequireNumber(Node node)
    {
        if (node.Type is not null && !node.IsNumber)
            throw new ODataException($"Arithmetic requires numbers, not {NameOf(node)}.");
    }

    private Node ParseUnary()
    {
        if (++_depth > MaxDepth)
            throw new ODataException($"The expression exceeds {MaxDepth} nested levels.");
        try
        {
            if (TakeName("not"))
            {
                var operand = Boolean(ParseUnary(), "not").Eval;
                return new Node(typeof(bool), row => !(bool?)operand(row));
            }
            if (TakeSymbol("-"))
            {
                var operand = ParseUnary();
                RequireNumber(operand);
                return new Node(operand.Type, row => operand.Eval(row) switch { long v => checked(-v), decimal v => -v, _ => null });
            }
            return ParsePrimary();
        }
        finally
        {
            _depth--;
        }
    }

    private Node ParsePrimary()
    {
        if (TakeSymbol("("))
        {
            var inner = ParseOr();
            Expect(")");
            return inner;
        }

        var token = Peek;
        _position++;
        switch (token.Kind)
        {
            case Kind.Literal or Kind.Text:
                return new Node(token.Value!.GetType(), _ => token.Value);
            case Kind.Name when TakeSymbol("("):
                return Call(token.Text, Arguments());
            case Kind.Name:
                if (token.Text == "null") return new Node(null, _ => null);
                if (token.Text is "true" or "false") return new Node(typeof(bool), _ => token.Text == "true");
                var index = _set.IndexOf(token.Text);
                if (index < 0)
                    throw new ODataException($"No property '{token.Text}' exists in type '{_set.Name}'.");
                return new Node(_set.Columns[index].Type, row => row[index]);
            default:
                throw new ODataException($"Unexpected {token.Text}.");
        }
    }

    private List<Node> Arguments()
    {
        var arguments = new List<Node>();
        if (TakeSymbol(")"))
            return arguments;
        do arguments.Add(ParseOr()); while (TakeSymbol(","));
        Expect(")");
        return arguments;
    }

    private static Node Call(string name, List<Node> arguments)
    {
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        var (text, integer, date) = (typeof(string), typeof(long), typeof(DateTime));

        Node Function(Type result, Type[] types, Func<object[], object?> body)
        {
            if (arguments.Count != types.Length)
                throw new ODataException($"{name} requires {types.Length} argument(s).");
            for (var i = 0; i < types.Length; i++)
                if (arguments[i].Type is { } actual && actual != types[i])
                    throw new ODataException($"{name} argument {i + 1} must be {EdmType.NameOf(types[i])}.");
            return new Node(result, row =>
            {
                var values = new object[types.Length];
                for (var i = 0; i < values.Length; i++)
                {
                    if (arguments[i].Eval(row) is not { } value)
                        return null;
                    values[i] = value;
                }
                return body(values);
            });
        }

        Node Rounding(Func<decimal, decimal> round)
        {
            if (arguments is not [var number])
                throw new ODataException($"{name} requires 1 argument(s).");
            RequireNumber(number);
            return new Node(typeof(decimal), row => number.Eval(row) is { } value ? round(Convert.ToDecimal(value)) : null);
        }

        return name switch
        {
            "substringof" => Function(typeof(bool), [text, text], v => ((string)v[1]).Contains((string)v[0], ignoreCase)),
            "contains" => Function(typeof(bool), [text, text], v => ((string)v[0]).Contains((string)v[1], ignoreCase)),
            "startswith" => Function(typeof(bool), [text, text], v => ((string)v[0]).StartsWith((string)v[1], ignoreCase)),
            "endswith" => Function(typeof(bool), [text, text], v => ((string)v[0]).EndsWith((string)v[1], ignoreCase)),
            "length" => Function(integer, [text], v => (long)((string)v[0]).Length),
            "indexof" => Function(integer, [text, text], v => (long)((string)v[0]).IndexOf((string)v[1], ignoreCase)),
            "replace" => Function(text, [text, text, text], v => (string)v[1] == "" ? v[0] : ((string)v[0]).Replace((string)v[1], (string)v[2], ignoreCase)),
            "substring" when arguments.Count == 2 => Function(text, [text, integer], v => Substring((string)v[0], (long)v[1], long.MaxValue)),
            "substring" => Function(text, [text, integer, integer], v => Substring((string)v[0], (long)v[1], (long)v[2])),
            "tolower" => Function(text, [text], v => ((string)v[0]).ToLowerInvariant()),
            "toupper" => Function(text, [text], v => ((string)v[0]).ToUpperInvariant()),
            "trim" => Function(text, [text], v => ((string)v[0]).Trim()),
            "concat" => Function(text, [text, text], v => string.Concat(v[0], v[1])),
            "year" => Function(integer, [date], v => (long)((DateTime)v[0]).Year),
            "month" => Function(integer, [date], v => (long)((DateTime)v[0]).Month),
            "day" => Function(integer, [date], v => (long)((DateTime)v[0]).Day),
            "hour" => Function(integer, [date], v => (long)((DateTime)v[0]).Hour),
            "minute" => Function(integer, [date], v => (long)((DateTime)v[0]).Minute),
            "second" => Function(integer, [date], v => (long)((DateTime)v[0]).Second),
            "date" => Function(date, [date], v => ((DateTime)v[0]).Date),
            "now" => Function(date, [], _ => DateTime.UtcNow),
            "round" => Rounding(v => Math.Round(v, MidpointRounding.AwayFromZero)),
            "floor" => Rounding(Math.Floor),
            "ceiling" => Rounding(Math.Ceiling),
            _ => throw new ODataException($"Unknown function '{name}'.")
        };
    }

    private static string Substring(string value, long start, long length)
    {
        start = Math.Clamp(start, 0, value.Length);
        return value.Substring((int)start, (int)Math.Clamp(length, 0, value.Length - start));
    }
}
