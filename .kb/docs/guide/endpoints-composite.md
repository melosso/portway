---
title: Composite Endpoints
description: "Call several proxy endpoints in sequence with one request, passing values between steps"
---

# Composite Endpoints

Composite endpoints call existing proxy endpoints in sequence. Each step calls a named proxy endpoint and can pass values from its response to later steps. The caller sends one request and receives one combined result. Execution stops at the first failing step.

:::warning
Composite endpoints have no rollback. Steps completed before a failure remain committed; use idempotent steps and a clean-up procedure for partial failures.
:::

:::info
Each step references an existing proxy endpoint by name. A step cannot target an endpoint whose `entity.json` contains a `Tenancy` block, the property that maps [tenant headers](/guide/tenant-headers) to columns, parameters or upstream headers. Such a step returns `403`.
:::

:::warning
A token with access to `composite/{name}` runs every step of that composite. Portway does not check the token's scope for the step endpoints.
:::

## Configuration

A composite endpoint is a proxy endpoint with `Type: Composite`:

```json [endpoints/Proxy/{CompositeName}/entity.json]
{
  "Type": "Composite",
  "Url": "http://internal-service/api",
  "Methods": ["POST"],
  "CompositeConfig": {
    "Name": "CreateOrder",
    "Description": "Creates order lines then the order header",
    "Steps": [
      {
        "Name": "CreateOrderLines",
        "Endpoint": "OrderLine",
        "Method": "POST",
        "IsArray": true,
        "ArrayProperty": "Lines",
        "TemplateTransformations": {
          "TransactionKey": "$guid"
        }
      },
      {
        "Name": "CreateOrderHeader",
        "Endpoint": "OrderHeader",
        "Method": "POST",
        "SourceProperty": "Header",
        "TemplateTransformations": {
          "TransactionKey": "$prev.CreateOrderLines.0.d.TransactionKey"
        }
      }
    ]
  }
}
```

All properties, including `DependsOn`: [Entity configuration](/reference/entity-config#composite).

## Template transformations

Transformations insert generated values or values from earlier steps:

| Template | Description |
|---|---|
| `$guid` | A GUID generated once per request; every step receives the same value |
| `$requestid` | The composite request id (GUID) |
| `$prev.StepName.property` | A property from an earlier step's response |

Nested and array values use dot notation:

```json
{
  "TemplateTransformations": {
    "TransactionKey": "$prev.CreateOrderLines.0.d.TransactionKey",
    "LineCount": "$prev.CreateOrderLines.length"
  }
}
```

A whole value of `${secret:NAME}` inserts a [secret](/reference/secrets#secret-store) from the request environment. Client body fields are never resolved. Every secret value a request uses, in step URLs, step headers and transformations, is replaced with `***` in the Composite response, including failure details. An encoded or transformed value is not masked.

## Request and response format

Request:

```http
POST /api/prod/composite/CreateOrder
Content-Type: application/json
Authorization: Bearer <token>

{
  "Header": {
    "CustomerCode": "CUST001",
    "OrderDate": "2024-03-15",
    "Reference": "PO-12345"
  },
  "Lines": [
    { "ProductCode": "PROD001", "Quantity": 5, "Price": 99.99 },
    { "ProductCode": "PROD002", "Quantity": 3, "Price": 149.99 }
  ]
}
```

Success response:

```json
{
  "success": true,
  "stepResults": {
    "CreateOrderLines": [
      { "d": { "TransactionKey": "abc-123", "LineNumber": 1, "ProductCode": "PROD001" } },
      { "d": { "TransactionKey": "abc-123", "LineNumber": 2, "ProductCode": "PROD002" } }
    ],
    "CreateOrderHeader": {
      "d": { "OrderNumber": "SO-001234", "TransactionKey": "abc-123", "Status": "Created" }
    }
  }
}
```

Failure response:

```json
{
  "success": false,
  "error": "Error executing step 'CreateOrderHeader'",
  "details": "Upstream returned HTTP 400",
  "step": "CreateOrderHeader",
  "statusCode": 400,
  "completedSteps": ["CreateOrderLines"]
}
```

The response status is the failing step's status. `details` contains the cause of the failure. The response body of the failing step is not returned; it is written to the server log at Debug level. `completedSteps` contains the steps completed before the failure.

## Troubleshooting

| Symptom | Resolution |
|---|---|
| "Endpoint not found" | The step's `Endpoint` must match an existing proxy endpoint name exactly (case-sensitive). |
| Transformation resolves to `null` | Check the `$prev.StepName.property` path and array indices against the referenced step's response. |
| Timeouts | Execution time is the sum of all steps. Test slow steps individually. |

Debug logging: [Log levels](/guide/monitoring#log-levels).

Each step logs its name, target URL and method at `Debug`.
