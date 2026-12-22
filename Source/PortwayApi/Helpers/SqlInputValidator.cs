using System.Text.Json;
using PortwayApi.Classes;
using Serilog;

namespace PortwayApi.Helpers;

public static class SqlInputValidator
{
    public static (bool IsValid, string? ErrorMessage, List<ValidationDetail>? Errors) Validate(
        JsonElement data,
        EndpointDefinition endpoint,
        string httpMethod)
    {
        var errors = new List<ValidationDetail>();

        // Check for empty request body
        if (data.ValueKind == JsonValueKind.Undefined || data.ValueKind == JsonValueKind.Null)
        {
            return (false, "Request body cannot be empty", null);
        }

        if (data.ValueKind != JsonValueKind.Object)
            return (false, "Request body must be a JSON object", null);

        var (aliasToDatabase, databaseToAlias) = ColumnMappingHelper.ParseColumnMappings(endpoint.AllowedColumns);
        var values = data.EnumerateObject().ToLookup(p => ColumnMappingHelper.PublicName(p.Name, aliasToDatabase, databaseToAlias), p => p.Value, StringComparer.OrdinalIgnoreCase);

        // Check required columns for POST (CREATE) operations
        if (httpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) && endpoint.RequiredColumns != null)
        {
            foreach (var requiredColumn in endpoint.RequiredColumns)
            {
                var supplied = values[requiredColumn];
                if (!supplied.Any() || supplied.Any(v => v.ValueKind == JsonValueKind.Null
                    || (v.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(v.GetString()))))
                {
                    errors.Add(new ValidationDetail(requiredColumn, $"{requiredColumn} is required"));
                }
            }
        }

        // Check allowed columns (with alias support)
        if (endpoint.AllowedColumns.Count > 0)
        {
            // Parse allowed columns to handle aliases (e.g., "EmployeeId;ID")
            var allowedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var column in endpoint.AllowedColumns)
            {
                var parts = column.Split(';');
                allowedFields.Add(parts[0]); // Add primary column name
                if (parts.Length > 1)
                {
                    allowedFields.Add(parts[1]); // Add alias if exists
                }
            }

            foreach (var property in data.EnumerateObject())
            {
                if (!allowedFields.Contains(property.Name))
                {
                    errors.Add(new ValidationDetail(property.Name, $"{property.Name} is not an allowed property"));
                }
            }
        }

        // Validate regex patterns
        if (endpoint.ColumnValidation != null)
        {
            foreach (var validation in endpoint.ColumnValidation)
            {
                string columnName = validation.Key;

                foreach (var supplied in values[columnName].Where(v => v.ValueKind == JsonValueKind.String))
                {
                    string? value = supplied.GetString();

                    if (!string.IsNullOrEmpty(value) && !string.IsNullOrEmpty(validation.Value.Regex)
                        && !ConfigPattern.IsMatch(value, validation.Value.Regex, columnName))
                    {
                        errors.Add(new ValidationDetail(columnName,
                            string.IsNullOrEmpty(validation.Value.ValidationMessage)
                                ? $"{columnName} does not match the required format"
                                : validation.Value.ValidationMessage));
                    }
                }
            }
        }

        if (errors.Any())
        {
            return (false, "Validation failed", errors);
        }

        return (true, null, null);
    }
}
