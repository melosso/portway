namespace PortwayApi.Classes.OpenApi;

using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using PortwayApi.Middleware;

/// <summary>
/// Documents the optional Idempotency-Key header and its 409 and 422 answers on every POST and PATCH operation
/// </summary>
public sealed class IdempotencyKeyDocumentFilter : IOpenApiDocumentTransformer
{
    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        foreach (var operation in (document.Paths ?? []).Values
            .SelectMany(p => p.Operations ?? [])
            .Where(o => o.Key == HttpMethod.Post || o.Key == HttpMethod.Patch)
            .Select(o => o.Value))
        {
            operation.Parameters ??= [];
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = IdempotencyMiddleware.HeaderName,
                In = ParameterLocation.Header,
                Required = false,
                Description = $"Client key for a safe retry. A retry with the same key and request returns the first response for {IdempotencyMiddleware.Retention.TotalHours:0} hours; 409 while the first request is running, 422 for a different request.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String, MinLength = 1, MaxLength = IdempotencyMiddleware.MaxKeyLength }
            });

            operation.Responses ??= new OpenApiResponses();
            foreach (var code in new[] { 409, 422 })
                operation.Responses.TryAdd(code.ToString(), new OpenApiResponseReference(StandardResponses.ResponseIdFor(code)));
        }

        return Task.CompletedTask;
    }
}
