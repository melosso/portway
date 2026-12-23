using Microsoft.OData;
using Microsoft.OData.Edm;
using Microsoft.OData.UriParser;
using Serilog;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace PortwayApi.Helpers;

/// <summary>
/// Helper class for handling column alias mappings in SQL endpoints
/// </summary>
public static class ColumnMappingHelper
{
    public const string InvalidExpression = "invalid expression";

    /// <summary>
    /// Names in a $filter outside the columns of the endpoint, by alias or database name. Anything the parser cannot prove to be an allowed column is refused
    /// </summary>
    public static IReadOnlyList<string> FindDisallowedFilterColumns(string? filter, IReadOnlyDictionary<string, string> aliasToDatabase) =>
        Disallowed(string.IsNullOrWhiteSpace(filter) ? [] : [filter], aliasToDatabase);

    /// <summary>
    /// Names in an $orderby outside the columns of the endpoint, by alias or database name
    /// </summary>
    public static IReadOnlyList<string> FindDisallowedOrderByColumns(string? orderby, IReadOnlyDictionary<string, string> aliasToDatabase)
    {
        if (string.IsNullOrWhiteSpace(orderby))
            return [];

        return SplitOrderBy(orderby) is { } terms ? Disallowed(terms, aliasToDatabase) : [InvalidExpression];
    }

    private static List<string> Disallowed(IEnumerable<string> expressions, IReadOnlyDictionary<string, string> aliasToDatabase)
    {
        var names = new List<string>();
        try
        {
            foreach (var expression in expressions)
                CollectColumns(new UriQueryExpressionParser(EmptyModel, MaxExpressionDepth).ParseFilter(expression), names);
        }
        catch (Exception ex) when (ex is ODataException or InsufficientExecutionStackException)
        {
            return [InvalidExpression];
        }

        return names.Where(name => !aliasToDatabase.ContainsKey(name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static readonly EdmModel EmptyModel = new();
    private const int MaxExpressionDepth = 100;

    private static void CollectColumns(QueryToken? token, List<string> names)
    {
        // MaxExpressionDepth does not limit operator chains
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (token)
        {
            case null or LiteralToken or CollectionLiteralToken:
                break;
            case EndPathToken path when path.NextToken is null:
                names.Add(path.Identifier);
                break;
            case EndPathToken { NextToken: InnerPathToken { NextToken: null } navigation } path:
                names.Add($"{navigation.Identifier}/{path.Identifier}");
                break;
            case EndPathToken path:
                CollectColumns(path.NextToken, names);
                break;
            case InnerPathToken path when path.NextToken is null:
                names.Add(path.Identifier);
                break;
            case InnerPathToken path:
                CollectColumns(path.NextToken, names);
                break;
            case BinaryOperatorToken binary:
                CollectColumns(binary.Left, names);
                CollectColumns(binary.Right, names);
                break;
            case UnaryOperatorToken unary:
                CollectColumns(unary.Operand, names);
                break;
            case InToken list:
                CollectColumns(list.Left, names);
                CollectColumns(list.Right, names);
                break;
            case FunctionCallToken call:
                CollectColumns(call.Source, names);
                foreach (var argument in call.Arguments)
                    CollectColumns(argument, names);
                break;
            case FunctionParameterToken argument:
                CollectColumns(argument.ValueToken, names);
                break;
            default:
                names.Add(token.Kind.ToString());
                break;
        }
    }

    // null when the expression is unbalanced or has an empty term
    private static List<string>? SplitOrderBy(string orderby)
    {
        var terms = new List<string>();
        var depth = 0;
        var start = 0;
        char? quote = null;

        for (var i = 0; i <= orderby.Length; i++)
        {
            var c = i < orderby.Length ? orderby[i] : ',';
            if (quote is not null)
            {
                if (i == orderby.Length)
                    return null;
                if (c == quote)
                    quote = null;
            }
            else if (c is '\'' or '"')
                quote = c;
            else if (c == '(')
                depth++;
            else if (c == ')')
                depth--;
            else if (c == ',' && depth == 0)
            {
                var term = StripDirection(orderby[start..i]);
                if (term.Length == 0)
                    return null;
                terms.Add(term);
                start = i + 1;
            }
        }

        return depth == 0 ? terms : null;
    }

    private static string StripDirection(string term)
    {
        term = term.Trim();
        foreach (var direction in (ReadOnlySpan<string>)[" asc", " desc"])
        {
            if (term.EndsWith(direction, StringComparison.OrdinalIgnoreCase))
                return term[..^direction.Length].TrimEnd();
        }

        return term;
    }

    /// <summary>
    /// Parses "DatabaseColumn;Alias" mappings into alias and database lookups
    /// </summary>
    public static (Dictionary<string, string> AliasToDatabase, Dictionary<string, string> DatabaseToAlias)
        ParseColumnMappings(List<string>? allowedColumns)
    {
        var aliasToDatabase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var databaseToAlias = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (allowedColumns == null || allowedColumns.Count == 0)
        {
            Log.Debug("No allowed columns provided for mapping");
            return (aliasToDatabase, databaseToAlias);
        }

        foreach (var columnDef in allowedColumns)
        {
            if (string.IsNullOrWhiteSpace(columnDef))
            {
                Log.Warning("Skipping empty column definition");
                continue;
            }

            var parts = columnDef.Split(';', StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length == 0)
            {
                // Handle the case where columnDef is just ";" or only contains separators
                Log.Warning("Skipping invalid column definition '{ColumnDef}' - contains only separators", columnDef);
                continue;
            }
            else if (parts.Length == 1)
            {
                // No semicolon found - use the column name as both database and alias
                var columnName = parts[0].Trim();
                if (!string.IsNullOrWhiteSpace(columnName))
                {
                    aliasToDatabase[columnName] = columnName;
                    databaseToAlias[columnName] = columnName;
                    Log.Debug("Column mapping: {ColumnName} -> {ColumnName} (no alias)", columnName, columnName);
                }
            }
            else if (parts.Length == 2)
            {
                // Semicolon found - map database column to alias
                var databaseColumn = parts[0].Trim();
                var alias = parts[1].Trim();

                if (!string.IsNullOrWhiteSpace(databaseColumn) && !string.IsNullOrWhiteSpace(alias))
                {
                    aliasToDatabase[alias] = databaseColumn;
                    databaseToAlias[databaseColumn] = alias;
                    Log.Debug("Column mapping: {Alias} -> {DatabaseColumn}", alias, databaseColumn);
                }
                else
                {
                    // Fallback: if either part is empty, use the non-empty part for both
                    var columnName = !string.IsNullOrWhiteSpace(databaseColumn) ? databaseColumn : alias;
                    if (!string.IsNullOrWhiteSpace(columnName))
                    {
                        aliasToDatabase[columnName] = columnName;
                        databaseToAlias[columnName] = columnName;
                        Log.Warning("Malformed column mapping '{ColumnDef}', falling back to: {ColumnName} -> {ColumnName}",
                            columnDef, columnName, columnName);
                    }
                }
            }
            else
            {
                // More than one semicolon - malformed, fallback to using the first part
                var columnName = parts[0].Trim();
                if (!string.IsNullOrWhiteSpace(columnName))
                {
                    aliasToDatabase[columnName] = columnName;
                    databaseToAlias[columnName] = columnName;
                    Log.Warning("Malformed column mapping '{ColumnDef}' (multiple semicolons), falling back to: {ColumnName} -> {ColumnName}",
                        columnDef, columnName, columnName);
                }
            }
        }

        Log.Debug("Parsed {Count} column mappings", aliasToDatabase.Count);
        return (aliasToDatabase, databaseToAlias);
    }

    /// <summary>
    /// Public name of a column given by alias or database name, or the name itself if it is not mapped
    /// </summary>
    public static string PublicName(string name, Dictionary<string, string> aliasToDatabase, Dictionary<string, string> databaseToAlias) =>
        databaseToAlias.GetValueOrDefault(aliasToDatabase.GetValueOrDefault(name, name), name);

    /// <summary>
    /// Converts alias column names to database column names
    /// </summary>
    public static string ConvertAliasesToDatabaseColumns(string? aliasColumns, Dictionary<string, string> aliasToDatabase)
    {
        if (string.IsNullOrWhiteSpace(aliasColumns) || aliasToDatabase.Count == 0)
        {
            return aliasColumns ?? string.Empty;
        }

        var aliases = aliasColumns.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(alias => alias.Trim())
            .Where(alias => !string.IsNullOrWhiteSpace(alias));

        var databaseColumns = new List<string>();

        foreach (var alias in aliases)
        {
            if (aliasToDatabase.TryGetValue(alias, out var databaseColumn))
            {
                databaseColumns.Add(databaseColumn);
                Log.Debug("Converted alias '{Alias}' to database column '{DatabaseColumn}'", alias, databaseColumn);
            }
            else
            {
                // If no mapping found, use the alias as-is (fallback behavior)
                databaseColumns.Add(alias);
                Log.Debug("No mapping found for alias '{Alias}', using as-is", alias);
            }
        }

        return string.Join(",", databaseColumns);
    }

    /// <summary>
    /// Validates that all requested alias columns are allowed
    /// </summary>
    public static (bool IsValid, List<string> InvalidAliases) ValidateAliasColumns(
        string? requestedAliases,
        Dictionary<string, string> aliasToDatabase)
    {
        if (string.IsNullOrWhiteSpace(requestedAliases))
        {
            return (true, new List<string>());
        }

        var aliases = requestedAliases.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(alias => alias.Trim())
            .Where(alias => !string.IsNullOrWhiteSpace(alias))
            .ToList();

        var invalidAliases = new List<string>();

        foreach (var alias in aliases)
        {
            if (!aliasToDatabase.ContainsKey(alias))
            {
                invalidAliases.Add(alias);
            }
        }

        bool isValid = invalidAliases.Count == 0;

        if (!isValid)
        {
            Log.Warning("Invalid alias columns requested: {InvalidAliases}", string.Join(", ", invalidAliases));
        }

        return (isValid, invalidAliases);
    }

    /// <summary>
    /// Gets all database column names
    /// </summary>
    public static List<string> GetDatabaseColumns(Dictionary<string, string> databaseToAlias)
    {
        return databaseToAlias.Keys.ToList();
    }

    /// <summary>
    /// Converts alias columns in a $filter expression to database columns
    /// </summary>
    public static string ConvertODataFilterAliases(string filterExpression, Dictionary<string, string> aliasToDatabase)
    {
        if (string.IsNullOrWhiteSpace(filterExpression) || aliasToDatabase.Count == 0)
        {
            return filterExpression;
        }

        var lookup = new Dictionary<string, string>(aliasToDatabase, StringComparer.OrdinalIgnoreCase);
        var aliases = string.Join('|', lookup.Keys.OrderByDescending(alias => alias.Length).Select(Regex.Escape));

        return Regex.Replace(filterExpression, $@"'(?:[^']|'')*'|\b(?:{aliases})\b",
            match => match.Value[0] == '\'' ? match.Value : lookup[match.Value],
            RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Converts alias columns in an $orderby expression to database columns
    /// </summary>
    public static string ConvertODataOrderByAliases(string orderByExpression, Dictionary<string, string> aliasToDatabase)
    {
        if (string.IsNullOrWhiteSpace(orderByExpression) || aliasToDatabase.Count == 0)
        {
            return orderByExpression;
        }

        var convertedOrderBy = orderByExpression;

        // Sort aliases by length (descending) to avoid partial replacements
        var sortedAliases = aliasToDatabase.Keys.OrderByDescending(alias => alias.Length);

        foreach (var alias in sortedAliases)
        {
            if (aliasToDatabase.TryGetValue(alias, out var databaseColumn))
            {
                // Word boundaries avoid partial matches
                var pattern = $@"\b{Regex.Escape(alias)}\b";
                convertedOrderBy = Regex.Replace(convertedOrderBy, pattern, databaseColumn, RegexOptions.IgnoreCase);
            }
        }

        return convertedOrderBy;
    }

    /// <summary>
    /// Renames database columns to aliases in query results
    /// </summary>
    public static List<Dictionary<string, object>> TransformQueryResultsToAliases(
        IEnumerable<object> results,
        Dictionary<string, string> databaseToAlias)
    {
        if (results == null || databaseToAlias.Count == 0)
        {
            // If no mapping needed, convert to dictionary format
            return results?.Select(r => ConvertToDictionary(r)).ToList() ?? new List<Dictionary<string, object>>();
        }

        var transformedResults = new List<Dictionary<string, object>>();

        foreach (var result in results)
        {
            var originalDict = ConvertToDictionary(result);
            var transformedDict = new Dictionary<string, object>();

            foreach (var kvp in originalDict)
            {
                var databaseColumn = kvp.Key;
                var value = kvp.Value;

                // Convert database column name to alias if mapping exists
                if (databaseToAlias.TryGetValue(databaseColumn, out var alias))
                {
                    transformedDict[alias] = value;
                    Log.Debug("Transformed result column: '{DatabaseColumn}' -> '{Alias}'", databaseColumn, alias);
                }
                else
                {
                    // If no mapping found, use the database column name as-is
                    transformedDict[databaseColumn] = value;
                    Log.Debug("No alias mapping for column '{DatabaseColumn}', using as-is", databaseColumn);
                }
            }

            transformedResults.Add(transformedDict);
        }

        Log.Debug("Transformed {Count} result records from database columns to aliases", transformedResults.Count);
        return transformedResults;
    }

    /// <summary>
    /// Converts a Dapper result to a dictionary
    /// </summary>
    private static Dictionary<string, object> ConvertToDictionary(object obj)
    {
        if (obj == null)
        {
            return new Dictionary<string, object>();
        }

        // Handle Dapper DynamicRow objects and other dictionary-like objects
        if (obj is IDictionary<string, object> dict)
        {
            return new Dictionary<string, object>(dict);
        }

        // Handle regular objects using reflection
        var result = new Dictionary<string, object>();
        var properties = obj.GetType().GetProperties();

        foreach (var property in properties)
        {
            try
            {
                var value = property.GetValue(obj);
                result[property.Name] = value ?? DBNull.Value;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to get value for property '{PropertyName}'", property.Name);
                result[property.Name] = DBNull.Value;
            }
        }

        return result;
    }
}
