using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;

namespace PortwayApi.Helpers;

/// <summary>
/// Error records written as RFC 9457 problem details: type, title, status and detail, followed by the record members
/// </summary>
public static class ProblemJson
{
    public const string MediaType = "application/problem+json";

    public static readonly IReadOnlyList<string> Members = ["type", "title", "status", "detail"];

    public static JsonObject Body(IErrorResponse error, int status)
    {
        var body = new JsonObject
        {
            ["type"] = "about:blank",
            ["title"] = ReasonPhrases.GetReasonPhrase(status),
            ["status"] = status,
            ["detail"] = error.Error
        };

        foreach (var (name, value) in JsonSerializer.SerializeToNode(error, error.GetType())!.AsObject())
        {
            body[name] = value?.DeepClone();
        }

        return body;
    }

    public static IResult Result(IErrorResponse error, int status)
        => Results.Json(Body(error, status), contentType: MediaType, statusCode: status);

    /// <summary>
    /// Writes the error with the status already set on the response
    /// </summary>
    public static Task WriteAsync(HttpResponse response, IErrorResponse error)
    {
        response.ContentType = MediaType;
        return response.WriteAsync(Body(error, response.StatusCode).ToJsonString(), response.HttpContext.RequestAborted);
    }
}

/// <summary>
/// An error record; Error is the problem detail
/// </summary>
public interface IErrorResponse
{
    string Error { get; }
}
