namespace PortwayApi.Classes.OpenApi;

using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using PortwayApi.Middleware;

/// <summary>
/// Documents the optional If-Match header on every unsafe operation and the Idempotency-Key header on every POST, PATCH and MERGE, with the codes of both checks
/// </summary>
public sealed class UnsafeMethodDocumentFilter : IOpenApiDocumentTransformer
{
    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        foreach (var (method, operation) in (document.Paths ?? []).Values.SelectMany(p => p.Operations ?? []))
        {
            var idempotent = method == HttpMethod.Post || method == HttpMethod.Patch || method.Method == "MERGE";
            if (!idempotent && method != HttpMethod.Put && method != HttpMethod.Delete && method.Method != "MERGE")
                continue;

            operation.Parameters ??= [];
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = "If-Match",
                In = ParameterLocation.Header,
                Required = false,
                Description = "ETag of a GET on the same URL. The request runs only while the resource still has this ETag; 412 otherwise. * requires that the resource exists.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            });

            if (idempotent)
            {
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = IdempotencyMiddleware.HeaderName,
                    In = ParameterLocation.Header,
                    Required = false,
                    Description = $"Client key for a safe retry. A retry with the same key and request returns the first response for {IdempotencyMiddleware.Retention.TotalHours:0} hours; 409 while the first request is running, 422 for a different request.",
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = IdempotencyMiddleware.MaxKeyLength }
                });
            }

            operation.Responses ??= new OpenApiResponses();
            foreach (var code in idempotent ? StandardErrorCodes.UnsafeMethod : [409, 412])
                operation.Responses.TryAdd(code.ToString(), new OpenApiResponseReference(StandardResponses.ResponseIdFor(code)));
        }

        return Task.CompletedTask;
    }
}
