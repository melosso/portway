using System.Text.Json;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace PortwayApi.Classes.OpenApi;

public sealed partial class DynamicEndpointDocumentFilter : IOpenApiDocumentTransformer
{
    private readonly ILogger<DynamicEndpointDocumentFilter> _logger;
    private readonly EnvironmentSettings _environmentSettings;
    private readonly IOptionsMonitor<OpenApiSettings> _openApiSettings;
    private readonly Services.SqlMetadataService _metadataService;

    public DynamicEndpointDocumentFilter(ILogger<DynamicEndpointDocumentFilter> logger, EnvironmentSettings environmentSettings, IOptionsMonitor<OpenApiSettings> openApiSettings, Services.SqlMetadataService metadataService)
    {
        _logger = logger;
        _environmentSettings = environmentSettings;
        _openApiSettings = openApiSettings;
        _metadataService = metadataService;
    }

    private static string TagFor(EndpointDefinition definition) => OpenApiTags.NameFor(definition);

    private string DeclareTag(OpenApiDocument document, EndpointDefinition definition, string? fallbackDescription = null) =>
        OpenApiTags.Declare(document, definition, TagFor(definition), _openApiSettings.CurrentValue, fallbackDescription: fallbackDescription);

    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        AddEndpointPaths(document);
        AddCompositeEndpoints(document);
        AddFileEndpoints(document);
        // metadata steps replace the 200 schemas built above
        ApplySqlMetadata(document);
        ApplyStaticMetadata(document);
        return Task.CompletedTask;
    }

    private void AddEndpointPaths(OpenApiDocument document)
    {

        try
        {
            // Remove any controller-discovered paths that we'll be replacing
            RemoveConflictingPaths(document);

            // Add documentation for each endpoint type
            AddSqlEndpoints(document);
            AddProxyEndpoints(document);
            AddWebhookEndpoints(document);
            AddStaticEndpoints(document);


            // Ensure application/json is added automatically to all operations with request bodies
            foreach (var path in document.Paths)
            {
                if (path.Value.Operations == null) continue;
                foreach (var operation in path.Value.Operations)
                {
                    if (operation.Value.RequestBody?.Content != null && !operation.Value.RequestBody.Content.ContainsKey("application/json"))
                    {
                        operation.Value.RequestBody.Content["application/json"] = new OpenApiMediaType
                        {
                            Schema = new OpenApiSchema { Type = JsonSchemaType.Object }
                        };
                    }
                }
            }

            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error applying document filter");
        }
    }

    private void RemoveConflictingPaths(OpenApiDocument document)
    {
        var pathsToRemove = document.Paths
            .Where(p => p.Key.Contains("{catchall}") || p.Key.Contains("api/{env}"))
            .Select(p => p.Key)
            .ToList();

        foreach (var path in pathsToRemove)
        {
            document.Paths.Remove(path);
        }
    }

    private void AddOperationToPath(IOpenApiPathItem pathItem, string method, OpenApiOperation operation)
    {
        var operationType = GetOperationType(method);
        if (operationType != null && pathItem.Operations != null)
        {
            pathItem.Operations[operationType] = operation;
        }
    }

    /// <summary>
    /// Gets the appropriate OpenAPI schema type for a given content type
    /// </summary>
    private static OpenApiSchema GetSchemaForContentType(string contentType)
    {
        if (contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
            return new OpenApiSchema { Type = JsonSchemaType.Object };

        return new OpenApiSchema { Type = JsonSchemaType.String };
    }

    /// <summary>
    /// Gets the operation summary, using custom summary if available or default format
    /// </summary>
    private string GetOperationSummary(string method, string endpointName, EndpointDefinition definition)
    {
        // Check if there's a custom summary for this method in MethodDescriptions
        if (definition.Documentation?.MethodDescriptions?.TryGetValue(method.ToUpper(), out var customSummary) == true
            && !string.IsNullOrWhiteSpace(customSummary))
        {
            return customSummary;
        }

        // Use Documentation.Summary if available for better descriptions
        if (!string.IsNullOrWhiteSpace(definition.Documentation?.Summary))
        {
            var summary = definition.Documentation.Summary.Trim();

            // Check if summary already starts with an action verb - if so, use it as-is for GET
            var startsWithActionVerb = summary.StartsWith("Retrieve", StringComparison.OrdinalIgnoreCase) ||
                                     summary.StartsWith("Get", StringComparison.OrdinalIgnoreCase) ||
                                     summary.StartsWith("Fetch", StringComparison.OrdinalIgnoreCase) ||
                                     summary.StartsWith("Load", StringComparison.OrdinalIgnoreCase);

            return method.ToUpper() switch
            {
                "GET" => startsWithActionVerb ? summary : $"Retrieve {summary.ToLower()}",
                "POST" => $"Create new {summary.ToLower()}",
                "PUT" => $"Update {summary.ToLower()}",
                "PATCH" => $"Partially update {summary.ToLower()}",
                "DELETE" => $"Delete {summary.ToLower()}",
                _ => $"{method} {summary}"
            };
        }

        // Return default format using DisplayName if available
        return $"{method} {endpointName}";
    }

    /// <summary>
    /// Gets the operation description, using custom description if available or default format
    /// </summary>
    internal static string GetOperationDescription(string method, string endpointName, EndpointDefinition definition)
    {
        // Check if there's a custom detailed description for this method in MethodDocumentation
        if (definition.Documentation?.MethodDocumentation?.TryGetValue(method.ToUpper(), out var customDocumentation) == true
            && !string.IsNullOrWhiteSpace(customDocumentation))
        {
            return customDocumentation;
        }

        // Use Documentation.Description if available for better descriptions
        if (!string.IsNullOrWhiteSpace(definition.Documentation?.Description))
        {
            return definition.Documentation.Description;
        }

        // Return default description based on endpoint type
        if (definition.IsSql)
        {
            return $"{method} {endpointName} records.";
        }
        else if (definition.Type == EndpointType.Files)
        {
            return method.ToUpper() switch
            {
                "GET" => $"Download content from the {endpointName} storage endpoint",
                "POST" => $"Upload content to the {endpointName} storage endpoint",
                _ => $"{method} operation for storage endpoint {endpointName}"
            };
        }
        else
        {
            return $"{method} {endpointName} resource.";
        }
    }

    /// <summary>
    /// Gets the operation description for static endpoints, using custom description if available or default format
    /// </summary>
    private string GetStaticOperationDescription(string method, string endpointName, EndpointDefinition definition, string contentType)
    {
        // Check if there's a custom description for this method
        if (definition.Documentation?.MethodDocumentation?.TryGetValue(method.ToUpper(), out var customDescription) == true
            && !string.IsNullOrWhiteSpace(customDescription))
        {
            return customDescription;
        }

        // Return default description for static endpoints
        return $"Returns {contentType} content from the {endpointName} endpoint.";
    }

    /// <summary>
    /// Load webhook documentation from entity.json file
    /// </summary>
    private Documentation? LoadWebhookDocumentation()
    {
        try
        {
            string webhookEntityPath = Path.Combine(EndpointHandler.DirectoryOf(EndpointType.Webhook), "entity.json");
            if (!File.Exists(webhookEntityPath))
            {
                _logger.LogWarning("Webhook entity.json not found at: {Path}", webhookEntityPath);
                return null;
            }

            string json = File.ReadAllText(webhookEntityPath);
            var webhookEntity = JsonSerializer.Deserialize<WebhookEntity>(json);
            return webhookEntity?.Documentation;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading webhook documentation");
            return null;
        }
    }

    // Helper classes for deserializing entity.json
    private sealed class WebhookEntity
    {
        public Documentation? Documentation { get; set; }
    }

}
