using Microsoft.OData.Edm;
using Microsoft.OData.UriParser;
using SqlKata;

namespace PortwayApi.Helpers;

internal static class ODataLikeGuard
{
    private const string EscapeCharacter = "!";
    private const string Wildcards = "%_[";
    private const int MaxExpressionDepth = 800;
    private static readonly EdmModel EmptyModel = new();

    public static void Apply(Query query, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return;

        var exactValues = new HashSet<string>(StringComparer.Ordinal);
        CheckComparisons(new UriQueryExpressionParser(EmptyModel, MaxExpressionDepth).ParseFilter(filter), exactValues);
        EscapeWildcards(query, exactValues);
    }

    private static void CheckComparisons(QueryToken? token, HashSet<string> exactValues)
    {
        switch (token)
        {
            case UnaryOperatorToken unary:
                CheckComparisons(unary.Operand, exactValues);
                break;
            case BinaryOperatorToken { OperatorKind: BinaryOperatorKind.And or BinaryOperatorKind.Or } logical:
                CheckComparisons(logical.Left, exactValues);
                CheckComparisons(logical.Right, exactValues);
                break;
            case BinaryOperatorToken { Left: FunctionCallToken call } comparison:
                CheckFunction(call, comparison.OperatorKind, comparison.Right as LiteralToken, exactValues);
                break;
            case BinaryOperatorToken { Right: FunctionCallToken call } mirrored:
                var kind = mirrored.OperatorKind == BinaryOperatorKind.LessThanOrEqual ? BinaryOperatorKind.GreaterThanOrEqual
                    : mirrored.OperatorKind == BinaryOperatorKind.GreaterThanOrEqual ? BinaryOperatorKind.LessThanOrEqual
                    : mirrored.OperatorKind;
                CheckFunction(call, kind, mirrored.Left as LiteralToken, exactValues);
                break;
        }
    }

    private static void CheckFunction(FunctionCallToken call, BinaryOperatorKind kind, LiteralToken? literal, HashSet<string> exactValues)
    {
        var supported = call.Name.ToLowerInvariant() switch
        {
            "tolower" or "toupper" => kind == BinaryOperatorKind.Equal,
            "indexof" => (kind, literal?.Value) is (BinaryOperatorKind.Equal, -1) or (BinaryOperatorKind.GreaterThanOrEqual, 0),
            _ => true
        };
        if (!supported)
            throw new NotSupportedException($"Function '{call.Name}' does not support operator '{kind}' with this value in $filter");

        if (literal?.Value is string text)
            exactValues.Add(text);
    }

    private static void EscapeWildcards(Query query, HashSet<string> exactValues)
    {
        foreach (var clause in query.Clauses)
        {
            if (clause is NestedCondition<Query> nested)
                EscapeWildcards(nested.Query, exactValues);
            else if (clause is BasicStringCondition { Value: string value } condition
                     && (condition.Operator != "like" || (!condition.CaseSensitive && exactValues.Contains(value)))
                     && value.AsSpan().ContainsAny(Wildcards))
            {
                condition.EscapeCharacter = EscapeCharacter;
                condition.Value = Escape(value);
            }
        }
    }

    private static string Escape(string value)
    {
        var escaped = value.Replace(EscapeCharacter, EscapeCharacter + EscapeCharacter);
        foreach (var wildcard in Wildcards)
            escaped = escaped.Replace(wildcard.ToString(), EscapeCharacter + wildcard);
        return escaped;
    }
}
