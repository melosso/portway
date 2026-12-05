using System.Text.Json.Nodes;
using Microsoft.OpenApi;

namespace PortwayApi.Classes.OpenApi;

public sealed partial class DynamicEndpointDocumentFilter
{
    /// <summary>
    /// Adds static endpoints to the OpenAPI document
    /// </summary>
    private void AddStaticEndpoints(OpenApiDocument document)
    {
        var staticEndpoints = EndpointHandler.GetStaticEndpoints();

        // Sort endpoints by endpoint name to ensure alphabetical order in documentation
        var sortedStaticEndpoints = staticEndpoints
            .OrderBy(ep => ep.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var endpoint in sortedStaticEndpoints)
        {
            string endpointName = endpoint.Key;
            var definition = endpoint.Value;

            // Skip private endpoints
            if (!OpenApiEndpointCatalog.IsDocumented(definition))
                continue;

            // Get effective environments for this endpoint (endpoint-specific or global fallback)
            var effectiveEnvironments = GetEffectiveEnvironments(definition);

            string documentationTag = DeclareTag(document, definition);

            // Get content type and filtering capability
            var contentType = definition.Properties?.GetValueOrDefault("ContentType", "text/plain")?.ToString() ?? "text/plain";
            var enableFiltering = (bool)(definition.Properties?.GetValueOrDefault("EnableFiltering", false) ?? false);

            // Create single OpenAPI path with environment parameter (use FullPath to include namespace if present)
            string path = OpenApiEndpointCatalog.BasePath(definition);

            if (!document.Paths.ContainsKey(path))
            {
                document.Paths[path] = new OpenApiPathItem { Operations = new Dictionary<HttpMethod, OpenApiOperation>() };
            }

            // Add GET operation
            var getOperation = new OpenApiOperation
            {
                OperationId = OpenApiEndpointCatalog.OperationId("GET", definition),
                Summary = definition.Documentation?.MethodDescriptions?.GetValueOrDefault("GET") ?? $"Get content from {endpointName}",
                Description = GetStaticOperationDescription("GET", endpointName, definition, contentType),
                Tags = new HashSet<OpenApiTagReference> { new OpenApiTagReference(documentationTag) },
                Parameters = new List<IOpenApiParameter>
                {
                    // Environment parameter
                    new OpenApiParameter
                    {
                        Name = "env",
                        In = ParameterLocation.Path,
                        Required = true,
                        Schema = new OpenApiSchema
                        {
                            Type = JsonSchemaType.String,
                            Enum = effectiveEnvironments.Select(e => (JsonNode?)JsonValue.Create(e)).Cast<JsonNode>().ToList()
                        },
                        Description = "Environment identifier"
                    }
                },
                Responses = new OpenApiResponses
                {
                    ["200"] = new OpenApiResponse
                    {
                        Description = "Successful response",
                        Content = new Dictionary<string, IOpenApiMediaType>
                        {
                            [contentType] = new OpenApiMediaType
                            {
                                Schema = enableFiltering && contentType.Contains("json")
                                    ? StaticCollectionSchema(new OpenApiSchema { Type = JsonSchemaType.Object })
                                    : contentType.Contains("json")
                                        ? new OpenApiSchema { Type = JsonSchemaType.Object, Description = "JSON content" }
                                        : new OpenApiSchema { Type = JsonSchemaType.String, Description = "Content" },
                                Examples = contentType.Contains("json")
                                    ? new Dictionary<string, IOpenApiExample>
                                    {
                                        ["sample_data"] = new OpenApiExample
                                        {
                                            Summary = "Sample JSON data",
                                            Value = enableFiltering
                                                ? new JsonObject { ["success"] = true, ["count"] = 1, ["value"] = new JsonArray { new JsonObject() }, ["nextLink"] = null }
                                                : new JsonArray { new JsonObject() }
                                        }
                                    }
                                    : new Dictionary<string, IOpenApiExample>
                                    {
                                        // SerializedValue keeps non-JSON bodies literal instead of quoting them as a JSON string
                                        ["sample_text"] = new OpenApiExample
                                        {
                                            Summary = "Sample text content",
                                            SerializedValue = "Hello world"
                                        }
                                    }
                            }
                        }
                    },
                    ["304"] = new OpenApiResponse
                    {
                        Description = "Not Modified - Content has not changed since last request",
                        Headers = new Dictionary<string, IOpenApiHeader>
                        {
                            ["Last-Modified"] = new OpenApiHeader
                            {
                                Description = "Date when the content was last modified",
                                Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "date-time" }
                            },
                            ["ETag"] = new OpenApiHeader
                            {
                                Description = "Entity tag for the current version of the content",
                                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                            }
                        }
                    },
                    ["401"] = new OpenApiResponse
                    {
                        Description = "Unauthorized - Missing or invalid authentication token",
                        Content = new Dictionary<string, IOpenApiMediaType>
                        {
                            ["application/json"] = new OpenApiMediaType
                            {
                                Schema = new OpenApiSchema
                                {
                                    Type = JsonSchemaType.Object,
                                    Properties = new Dictionary<string, IOpenApiSchema>
                                    {
                                        ["error"] = new OpenApiSchema { Type = JsonSchemaType.String }
                                    }
                                },
                                Example = new JsonObject
                                {
                                    ["error"] = JsonValue.Create("Unauthorized access. Valid Bearer token required."),
                                    ["success"] = JsonValue.Create(false)
                                }
                            }
                        }
                    },
                    ["403"] = new OpenApiResponse
                    {
                        Description = "Forbidden - Insufficient permissions",
                        Content = new Dictionary<string, IOpenApiMediaType>
                        {
                            ["application/json"] = new OpenApiMediaType
                            {
                                Schema = new OpenApiSchema
                                {
                                    Type = JsonSchemaType.Object,
                                    Properties = new Dictionary<string, IOpenApiSchema>
                                    {
                                        ["error"] = new OpenApiSchema { Type = JsonSchemaType.String }
                                    }
                                },
                                Example = new JsonObject
                                {
                                    ["error"] = JsonValue.Create("Environment 'production' is not allowed for this endpoint"),
                                    ["success"] = JsonValue.Create(false)
                                }
                            }
                        }
                    },
                    ["404"] = new OpenApiResponse
                    {
                        Description = "Not Found - Resource not found",
                        Content = new Dictionary<string, IOpenApiMediaType>
                        {
                            ["application/json"] = new OpenApiMediaType
                            {
                                Schema = new OpenApiSchema
                                {
                                    Type = JsonSchemaType.Object,
                                    Properties = new Dictionary<string, IOpenApiSchema>
                                    {
                                        ["error"] = new OpenApiSchema { Type = JsonSchemaType.String }
                                    }
                                },
                                Examples = new Dictionary<string, IOpenApiExample>
                                {
                                    ["endpoint_not_found"] = new OpenApiExample
                                    {
                                        Summary = "Endpoint not found",
                                        Value = new JsonObject
                                        {
                                            ["error"] = JsonValue.Create($"Endpoint '{endpointName}' not found")
                                        }
                                    },
                                    ["content_not_found"] = new OpenApiExample
                                    {
                                        Summary = "Content not found",
                                        Value = new JsonObject
                                        {
                                            ["error"] = JsonValue.Create("Content not found")
                                        }
                                    }
                                }
                            }
                        }
                    },
                    ["406"] = new OpenApiResponse
                    {
                        Description = "Not Acceptable - Content negotiation failed",
                        Content = new Dictionary<string, IOpenApiMediaType>
                        {
                            ["application/json"] = new OpenApiMediaType
                            {
                                Schema = new OpenApiSchema
                                {
                                    Type = JsonSchemaType.Object,
                                    Properties = new Dictionary<string, IOpenApiSchema>
                                    {
                                        ["error"] = new OpenApiSchema { Type = JsonSchemaType.String },
                                        ["detail"] = new OpenApiSchema { Type = JsonSchemaType.String },
                                        ["availableContentType"] = new OpenApiSchema { Type = JsonSchemaType.String }
                                    }
                                },
                                Example = new JsonObject
                                {
                                    ["error"] = JsonValue.Create("Not Acceptable"),
                                    ["detail"] = JsonValue.Create($"Endpoint provides '{contentType}' but client accepts 'text/html'"),
                                    ["availableContentType"] = JsonValue.Create(contentType)
                                }
                            }
                        }
                    },
                    ["500"] = new OpenApiResponse
                    {
                        Description = "Internal Server Error",
                        Content = new Dictionary<string, IOpenApiMediaType>
                        {
                            ["application/json"] = new OpenApiMediaType
                            {
                                Schema = new OpenApiSchema
                                {
                                    Type = JsonSchemaType.Object,
                                    Properties = new Dictionary<string, IOpenApiSchema>
                                    {
                                        ["type"] = new OpenApiSchema { Type = JsonSchemaType.String },
                                        ["title"] = new OpenApiSchema { Type = JsonSchemaType.String },
                                        ["status"] = new OpenApiSchema { Type = JsonSchemaType.Integer },
                                        ["detail"] = new OpenApiSchema { Type = JsonSchemaType.String }
                                    }
                                },
                                Example = new JsonObject
                                {
                                    ["type"] = JsonValue.Create("https://tools.ietf.org/html/rfc7231#section-6.6.1"),
                                    ["title"] = JsonValue.Create("Error"),
                                    ["status"] = JsonValue.Create(500),
                                    ["detail"] = JsonValue.Create("Error processing. Please check the logs for more details.")
                                }
                            }
                        }
                    }
                }
            };

            // Add OData parameters if filtering is enabled and content supports filtering
            if (enableFiltering && (contentType.Contains("json") || contentType.Contains("xml")))
            {
                getOperation.Parameters.Add(new OpenApiParameter
                {
                    Name = "$select",
                    In = ParameterLocation.Query,
                    Required = false,
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                    Description = "Select specific fields (OData $select)"
                });

                getOperation.Parameters.Add(new OpenApiParameter
                {
                    Name = "$filter",
                    In = ParameterLocation.Query,
                    Required = false,
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                    Description = "Filter results (OData $filter)"
                });

                getOperation.Parameters.Add(new OpenApiParameter
                {
                    Name = "$orderby",
                    In = ParameterLocation.Query,
                    Required = false,
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                    Description = "Sort results (OData $orderby)"
                });

                getOperation.Parameters.Add(new OpenApiParameter
                {
                    Name = "$top",
                    In = ParameterLocation.Query,
                    Required = false,
                    Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Default = JsonValue.Create(10) },
                    Description = "Maximum number of results (OData $top)"
                });

                getOperation.Parameters.Add(new OpenApiParameter
                {
                    Name = "$skip",
                    In = ParameterLocation.Query,
                    Required = false,
                    Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Default = JsonValue.Create(0) },
                    Description = "Number of results to skip (OData $skip)"
                });

                if (contentType.Contains("json"))
                {
                    getOperation.Parameters.Add(new OpenApiParameter
                    {
                        Name = "$count",
                        In = ParameterLocation.Query,
                        Required = false,
                        Schema = new OpenApiSchema { Type = JsonSchemaType.Boolean },
                        Description = "Add totalCount, the number of matching items before paging"
                    });
                }
            }

            StandardResponses.AddErrors(getOperation, ApiOperationKind.Static);

            document.Paths[path].Operations![HttpMethod.Get] = getOperation;

            // Static endpoints serve QUERY through the same read path, so a filterable one also documents the body form
            if (enableFiltering && (contentType.Contains("json") || contentType.Contains("xml")))
            {
                document.Paths[path].Operations![OpenApiHttpMethods.Query] = BuildStaticQueryOperation(getOperation, definition);
            }
        }
    }

    /// <summary>
    /// Collection envelope of a filterable static JSON endpoint
    /// </summary>
    internal static OpenApiSchema StaticCollectionSchema(IOpenApiSchema item) => new()
    {
        Type = JsonSchemaType.Object,
        Properties = new Dictionary<string, IOpenApiSchema>
        {
            ["success"] = new OpenApiSchema { Type = JsonSchemaType.Boolean },
            ["count"] = new OpenApiSchema { Type = JsonSchemaType.Integer },
            ["value"] = new OpenApiSchema { Type = JsonSchemaType.Array, Items = item },
            ["nextLink"] = new OpenApiSchema { Type = JsonSchemaType.String | JsonSchemaType.Null },
            ["totalCount"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Description = "Number of matching items before paging; included with $count=true" }
        }
    };

    /// <summary>
    /// Mirrors a static GET as a QUERY operation whose OData criteria travel in the body instead of the URL
    /// </summary>
    private static OpenApiOperation BuildStaticQueryOperation(OpenApiOperation getOperation, EndpointDefinition definition)
    {
        var queryOperation = new OpenApiOperation
        {
            Tags = getOperation.Tags,
            Summary = getOperation.Summary,
            Description = getOperation.Description,
            OperationId = OpenApiEndpointCatalog.OperationId("QUERY", definition),
            Deprecated = getOperation.Deprecated,
            Responses = getOperation.Responses,
            // OData criteria move into the body, so only the path parameters are copied
            Parameters = getOperation.Parameters?
                .Where(p => p.In == ParameterLocation.Path)
                .ToList(),
            RequestBody = new OpenApiRequestBody
            {
                Description = "Query criteria (RFC 10008). Send OData-style fields in the body instead of the URL",
                Content = new Dictionary<string, IOpenApiMediaType>
                {
                    ["application/json"] = new OpenApiMediaType
                    {
                        Schema = new OpenApiSchema
                        {
                            Type = JsonSchemaType.Object,
                            Properties = new Dictionary<string, IOpenApiSchema>
                            {
                                ["select"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "Comma-separated fields to return" },
                                ["filter"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "OData $filter expression" },
                                ["orderby"] = new OpenApiSchema { Type = JsonSchemaType.String, Description = "OData $orderby expression" },
                                ["top"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Default = JsonValue.Create(10) },
                                ["skip"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Default = JsonValue.Create(0) },
                                ["count"] = new OpenApiSchema { Type = JsonSchemaType.Boolean, Description = "Adds totalCount. Applies to JSON content" }
                            }
                        }
                    }
                }
            }
        };

        return queryOperation;
    }
}
