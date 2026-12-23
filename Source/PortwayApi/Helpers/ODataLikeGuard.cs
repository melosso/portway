using Microsoft.OData.Edm;
using Microsoft.OData.UriParser;

namespace PortwayApi.Helpers;

internal static class ODataLikeGuard
{
    private const int MaxExpressionDepth = 800;
    private static readonly EdmModel EmptyModel = new();

    public static void Check(string? filter)
    {
        if (!string.IsNullOrWhiteSpace(filter))
            CheckComparisons(new UriQueryExpressionParser(EmptyModel, MaxExpressionDepth).ParseFilter(filter));
    }

    private static void CheckComparisons(QueryToken? token)
    {
        switch (token)
        {
            case UnaryOperatorToken unary:
                CheckComparisons(unary.Operand);
                break;
            case BinaryOperatorToken { OperatorKind: BinaryOperatorKind.And or BinaryOperatorKind.Or } logical:
                CheckComparisons(logical.Left);
                CheckComparisons(logical.Right);
                break;
            case BinaryOperatorToken { Left: FunctionCallToken call } comparison:
                CheckFunction(call, comparison.OperatorKind, comparison.Right as LiteralToken);
                break;
            case BinaryOperatorToken { Right: FunctionCallToken call } mirrored:
                var kind = mirrored.OperatorKind == BinaryOperatorKind.LessThanOrEqual ? BinaryOperatorKind.GreaterThanOrEqual
                    : mirrored.OperatorKind == BinaryOperatorKind.GreaterThanOrEqual ? BinaryOperatorKind.LessThanOrEqual
                    : mirrored.OperatorKind;
                CheckFunction(call, kind, mirrored.Left as LiteralToken);
                break;
        }
    }

    private static void CheckFunction(FunctionCallToken call, BinaryOperatorKind kind, LiteralToken? literal)
    {
        var supported = call.Name.ToLowerInvariant() switch
        {
            "tolower" or "toupper" => kind == BinaryOperatorKind.Equal,
            "indexof" => (kind, literal?.Value) is (BinaryOperatorKind.Equal, -1) or (BinaryOperatorKind.GreaterThanOrEqual, 0),
            _ => true
        };
        if (!supported)
            throw new NotSupportedException($"Function '{call.Name}' does not support operator '{kind}' with this value in $filter");
    }
}
