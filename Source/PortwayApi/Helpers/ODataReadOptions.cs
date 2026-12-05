using System.Collections.Frozen;

namespace PortwayApi.Helpers;

/// <summary>
/// Read options of GET or QUERY
/// </summary>
public sealed record ODataReadOptions(string? Select, string? Filter, string? OrderBy, string? Expand, bool Count, int Top, int Skip)
{
    public static readonly FrozenSet<string> SqlOptions = Options("$select", "$filter", "$orderby", "$expand", "$count", "$top", "$skip");

    public static readonly FrozenSet<string> SqlFunctionOptions = Options("$select", "$filter", "$orderby", "$expand", "$top", "$skip");

    public static readonly FrozenSet<string> StaticJsonOptions = Options("$select", "$filter", "$orderby", "$count", "$top", "$skip");

    public static readonly FrozenSet<string> StaticXmlOptions = Options("$select", "$filter", "$orderby", "$top", "$skip");

    public static readonly FrozenSet<string> PagingOptions = Options("$top", "$skip");

    public static readonly FrozenSet<string> NoOptions = FrozenSet<string>.Empty;

    private static FrozenSet<string> Options(params string[] names) => names.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Error for an option outside <paramref name="supported"/>, a repeated option or negative paging; null when the request is valid
    /// </summary>
    public string? Refusal(IEnumerable<string> optionNames, IReadOnlySet<string> supported)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in optionNames)
        {
            if (!supported.Contains(name))
                return $"Query option '{name}' is not supported by this endpoint.";
            if (!seen.Add(name))
                return $"Query option '{name}' is repeated.";
        }

        return Top < 0 || Skip < 0 ? "$top and $skip must be zero or greater" : null;
    }

    /// <summary>
    /// Link to the page after this one with the same read options; null for a zero page size
    /// </summary>
    public string? NextLink(string path, int top)
    {
        if (top <= 0)
            return null;

        var link = $"{path}?$top={top}&$skip={Skip + top}";
        if (!string.IsNullOrWhiteSpace(Select))
            link += $"&$select={Uri.EscapeDataString(Select)}";
        if (!string.IsNullOrWhiteSpace(Filter))
            link += $"&$filter={Uri.EscapeDataString(Filter)}";
        if (!string.IsNullOrWhiteSpace(OrderBy))
            link += $"&$orderby={Uri.EscapeDataString(OrderBy)}";
        if (!string.IsNullOrWhiteSpace(Expand))
            link += $"&$expand={Uri.EscapeDataString(Expand)}";
        if (Count)
            link += "&$count=true";
        return link;
    }

    /// <summary>
    /// Parses a $count value. Valid values are true and false.
    /// </summary>
    public static bool TryParseCount(string? value, out bool count)
    {
        count = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        return value is null || count || string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
    }
}
