using System.Text.Json.Nodes;
using Microsoft.OpenApi;

namespace PortwayApi.Classes.OpenApi;

public sealed partial class DynamicEndpointDocumentFilter
{

    private void AddWebhookEndpoints(OpenApiDocument document)
    {
        var webhookEndpoints = EndpointHandler.GetSqlWebhookEndpoints();
        if (webhookEndpoints == null || webhookEndpoints.Count == 0)
        {
            return; // Skip adding webhook endpoints to docs if none exist
        }

        // Emit one namespaced POST path per webhook endpoint: /api/{env}/{namespace}/{name}/{webhookId}
        foreach (var webhook in webhookEndpoints)
        {
            var definition = webhook.Value;

            if (!OpenApiEndpointCatalog.IsDocumented(definition))
                continue;

            string path = $"{OpenApiEndpointCatalog.BasePath(definition)}/{{webhookId}}";

            // Effective environments and documentation are resolved per endpoint
            var effectiveEnvironments = GetEffectiveEnvironments(definition);
            var webhookDocumentation = definition.Documentation ?? LoadWebhookDocumentation();
            var webhookTag = DeclareTag(document, definition, webhookDocumentation?.TagDescription);

            // Create path item if it doesn't exist
            if (!document.Paths.ContainsKey(path))
            {
                document.Paths[path] = new OpenApiPathItem { Operations = new Dictionary<HttpMethod, OpenApiOperation>() };
            }

            // Create webhook POST operation
            var webhookOperation = new OpenApiOperation
            {
                Tags = new HashSet<OpenApiTagReference> { new(webhookTag) },
                Summary = webhookDocumentation?.MethodDescriptions?.GetValueOrDefault("POST") ?? "Process incoming request",
                Description = (webhookDocumentation?.MethodDocumentation?.GetValueOrDefault("POST") ?? "Receives and processes a request payload") + VerificationNote(definition),
                OperationId = OpenApiEndpointCatalog.OperationId("POST", definition),
                Parameters = new List<IOpenApiParameter>
            {
                new OpenApiParameter()
                {
                    Name = "env",
                    In = ParameterLocation.Path,
                    Required = true,
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.String,
                        Enum = effectiveEnvironments.Select(e => (JsonNode?)JsonValue.Create(e)).Cast<JsonNode>().ToList()
                    },
                    Description = "Target environment"
                },
                new OpenApiParameter()
                {
                    Name = "webhookId",
                    In = ParameterLocation.Path,
                    Required = true,
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                    Description = "Webhook identifier"
                }
            },
                RequestBody = new OpenApiRequestBody
                {
                    Description = "Webhook payload (any valid JSON)",
                    Required = true,
                    Content = new Dictionary<string, IOpenApiMediaType>
                    {
                        ["application/json"] = new OpenApiMediaType
                        {
                            Schema = new OpenApiSchema
                            {
                                Type = JsonSchemaType.Object
                            }
                        }
                    }
                },
                Responses = new OpenApiResponses
                {
                    ["201"] = new OpenApiResponse
                    {
                        Description = "Created - Webhook stored",
                        Content = new Dictionary<string, IOpenApiMediaType>
                        {
                            ["application/json"] = new OpenApiMediaType
                            {
                                Schema = new OpenApiSchema
                                {
                                    Type = JsonSchemaType.Object,
                                    Properties = new Dictionary<string, IOpenApiSchema>
                                    {
                                        ["success"] = new OpenApiSchema { Type = JsonSchemaType.Boolean },
                                        ["message"] = new OpenApiSchema { Type = JsonSchemaType.String, Examples = [JsonValue.Create("Webhook stored.")] },
                                        ["result"] = new OpenApiSchema { Type = JsonSchemaType.Object | JsonSchemaType.Null },
                                        ["id"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Examples = [JsonValue.Create(12345)] }
                                    }
                                },
                                Example = new JsonObject
                                {
                                    ["success"] = JsonValue.Create(true),
                                    ["message"] = JsonValue.Create("Webhook stored."),
                                    ["result"] = null,
                                    ["id"] = JsonValue.Create(12345)
                                }
                            }
                        }
                    },
                    ["400"] = new OpenApiResponse
                    {
                        Description = "Bad Request - Invalid request",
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
                                        ["success"] = new OpenApiSchema { Type = JsonSchemaType.Boolean, Examples = [JsonValue.Create(false)] }
                                    }
                                },
                                Example = new JsonObject
                                {
                                    ["error"] = JsonValue.Create(Helpers.JsonBody.InvalidMessage),
                                    ["success"] = JsonValue.Create(false)
                                }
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
                                    ["error"] = JsonValue.Create("Unauthorized access. Valid authentication token required."),
                                    ["success"] = JsonValue.Create(false)
                                }
                            }
                        }
                    },
                    ["403"] = new OpenApiResponse
                    {
                        Description = "Forbidden - Token valid but insufficient permissions",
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
                                    ["error"] = JsonValue.Create("Environment 'production' is not allowed."),
                                    ["success"] = JsonValue.Create(false)
                                }
                            }
                        }
                    },
                    ["404"] = new OpenApiResponse
                    {
                        Description = "Not Found - Resource not found or not configured",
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
                                        ["success"] = new OpenApiSchema { Type = JsonSchemaType.Boolean, Examples = [JsonValue.Create(false)] }
                                    }
                                },
                                Example = new JsonObject
                                {
                                    ["error"] = JsonValue.Create("Webhook not found."),
                                    ["success"] = JsonValue.Create(false)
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

            StandardResponses.AddErrors(webhookOperation, ApiOperationKind.Webhook);

            if (definition.Verification?.Values.Any(r => r.Deduplicate) == true)
            {
                webhookOperation.Responses["200"] = new OpenApiResponse
                {
                    Description = "OK - Duplicate delivery ignored",
                    Content = new Dictionary<string, IOpenApiMediaType>
                    {
                        ["application/json"] = new OpenApiMediaType
                        {
                            Schema = new OpenApiSchema
                            {
                                Type = JsonSchemaType.Object,
                                Properties = new Dictionary<string, IOpenApiSchema>
                                {
                                    ["success"] = new OpenApiSchema { Type = JsonSchemaType.Boolean },
                                    ["message"] = new OpenApiSchema { Type = JsonSchemaType.String },
                                    ["result"] = new OpenApiSchema { Type = JsonSchemaType.Object | JsonSchemaType.Null }
                                }
                            },
                            Example = new JsonObject
                            {
                                ["success"] = JsonValue.Create(true),
                                ["message"] = JsonValue.Create("Duplicate delivery ignored."),
                                ["result"] = null
                            }
                        }
                    }
                };
                webhookOperation.Responses["422"] = new OpenApiResponseReference(StandardResponses.ResponseIdFor(422));
            }

            document.Paths[path].Operations![HttpMethod.Post] = webhookOperation;
        }
    }

    private static string VerificationNote(EndpointDefinition definition) =>
        definition.Verification is not { Count: > 0 } rules
            ? string.Empty
            : "\n\nVerified ids: " + string.Join("; ", rules.Select(r => $"`{r.Key}` ({r.Value.Scheme}, header `{r.Value.RequiredHeader}`)"))
              + ". A verified id accepts its signature or credential only. Other ids require a Bearer token.";
}
