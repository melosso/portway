using System.Text.Json.Serialization;

namespace PortwayApi.Helpers;

// 422 Validation error
public sealed record ValidationErrorResponse(
    [property: JsonPropertyName("success")] bool Success,
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("details")] IReadOnlyList<ValidationDetail> Details) : IErrorResponse
{
    public static ValidationErrorResponse Of(
        IEnumerable<ValidationDetail> details, string error = "Validation failed")
        => new(false, error, [.. details]);
}
