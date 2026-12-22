---
title: Static Endpoints
description: "Serve pre-defined JSON, XML, or CSV files with optional OData filtering"
---

# Static Endpoints

Static endpoints return the contents of a file stored next to the endpoint configuration.

## Configuration

Each endpoint is a folder `endpoints/Static/{EndpointName}/` with `entity.json` and the content file:

```
endpoints/Static/ProductionMachine/
├── entity.json
└── summary.xml
```

```json [endpoints/Static/ProductionMachine/entity.json]
{
  "ContentType": "application/xml",
  "ContentFile": "summary.xml",
  "EnableFiltering": true,
  "Hidden": false,
  "AllowedEnvironments": ["prod", "dev"],
  "Documentation": {
    "TagDescription": "Production machine data",
    "MethodDescriptions": {
      "GET": "Retrieve machine details"
    }
  }
}
```

All properties, types and defaults: [Entity configuration](/reference/entity-config#static).

`ContentFile` resolves against the endpoint folder and may use `..` to reach a file elsewhere. The gateway's own files stay hidden: `auth.db`, `mcp.db`, `metrics.db`, `portway.key`, `.env`, and the `tokens/`, `.core/`, `.backups/` and `environments/` folders answer 404.

## Supported content types

| Format | MIME type | OData filtering |
|---|---|---|
| JSON | `application/json` | Supported |
| XML | `application/xml` | Supported |
| CSV | `text/csv` | Not supported |
| Plain text | `text/plain` | Not supported |
| Images | `image/*` | Not supported |

## OData filtering

With `EnableFiltering: true`, JSON and XML static endpoints accept `$select`, `$filter`, `$orderby`, `$top` and `$skip`. JSON endpoints also accept `$count`.

```http
GET /api/prod/ProductionMachine?$filter=status eq 'running'&$top=5&$orderby=name
GET /api/prod/ProductionMachine?$select=id,name,status
```

A filtered JSON response contains `nextLink` with the next page URL if more items match, and `totalCount` with `$count=true`. `$top` defaults to `10`.

Filtered responses include these headers:

- `X-Filtering-Status: Applied`
- `X-Total-Count`: item count after filtering, before paging
- `X-Returned-Count`: item count in the response

As expected, invalid or repeated `$` options, negative `$top` or `$skip` values, and any `$` option on an endpoint without filtering return `400`.