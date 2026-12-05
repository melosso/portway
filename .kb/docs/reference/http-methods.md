---
title: HTTP Methods
description: "HTTP methods per endpoint type: GET, QUERY, POST, PUT, PATCH, DELETE and MERGE"
---

# HTTP Methods

`AllowedMethods` (SQL) or `Methods` (proxy) in `entity.json` sets the accepted methods of an endpoint.

## Overview

| Method | Meaning | SQL | Proxy | Composite | Static | File |
|---|---|:---:|:---:|:---:|:---:|:---:|
| `GET` | Read with OData query parameters | ✅ | ✅ | ❌ | ✅ | ✅ |
| `QUERY` | Read with the query in the request body | ✅ | ✅ | ❌ | ✅ | ❌ |
| `POST` | Create a record, or call a composite endpoint | ✅ | ✅ | ✅ | ❌ | ✅ |
| `PUT` | Full update | ✅ | ✅ | ❌ | ❌ | ❌ |
| `PATCH` | Partial update | ✅ | ✅ | ❌ | ❌ | ❌ |
| `DELETE` | Remove a record or file | ✅ | ✅ | ❌ | ❌ | ✅ |
| `MERGE` | Partial update under its OData name | ✅ | ✅ | ❌ | ❌ | ❌ |

Valid values: `GET`, `POST`, `PUT`, `PATCH`, `DELETE`, `MERGE`, `QUERY`; other values fail endpoint loading. File endpoints use upload (`POST`), download and list (`GET`) and delete (`DELETE`).

## GET

Read with OData query options in the URL:

```http
GET /api/prod/Products?$filter=Price gt 20&$orderby=Name&$top=10
```

Query syntax: [OData](/reference/odata). Related rows on SQL Table and View endpoints: [`$expand`](/reference/expand).

## QUERY

The `QUERY` method (RFC 10008) is a safe, idempotent read with the criteria in the request body, for long queries or criteria that must stay out of access logs:

```http
QUERY /api/prod/Inventory/StockLevels
Content-Type: application/json

{
  "select": "Sku,Warehouse,Quantity",
  "filter": "Quantity lt 10 and Warehouse eq 'AMS'",
  "orderby": "Quantity",
  "top": 25,
  "skip": 0
}
```

Body fields: `select`, `filter`, `orderby`, `top`, `skip`. The response equals the corresponding GET.

* The accepted content type is `application/json`. Other types return `415`.
* Responses are cacheable; the cache key includes a hash of the body.
* The response includes `Content-Location` with the equivalent GET URL.
* Composite and webhook endpoints return `405`.

## POST, PUT, PATCH and DELETE

SQL endpoints write through one of two strategies:

| Strategy | Behavior |
|---|---|
| Stored procedure (default) | The procedure receives `@Method` (`INSERT`, `UPDATE`, `PATCH`, `DELETE`) and the payload columns ([SQL Endpoints](/guide/endpoints-sql)) |
| Table write mode (`"WriteMode": "Table"`) | Parameterized statements limited to `AllowedColumns` and keyed on `PrimaryKey` |

A `PUT` sends the full record with the primary key; `PATCH` sends changed columns with the primary key; `DELETE` takes the key from the URL:

```http
DELETE /api/prod/Products?id=abc123
```

Proxy endpoints forward these methods unchanged unless a translation applies.

## Retrying writes

The gateway doesn't accept an `Idempotency-Key` header. A repeated write will trigger the same event:

| Endpoint | Repeated request |
|---|---|
| SQL table write mode | `POST` with the key in the body returns `409`. `POST` to a table with a database-generated key creates a second row. `PUT` and `PATCH` write the same values. `DELETE` returns `404` |
| SQL stored procedure | The procedure runs again. The result depends on the procedure |
| Proxy | The request is sent to the upstream again. `Retry` and `FallbackUrls` also resend `POST` ([Entity configuration](/reference/entity-config#proxy)) |
| Composite | Every step runs again. Steps are not a transaction ([Composite Endpoints](/guide/endpoints-composite)) |
| Webhook | `Deduplicate: true` stores a delivery once ([Webhook Endpoints](/guide/endpoints-webhook#deduplication)) |

Retry a `POST` after a timeout or a `5xx` response if the endpoint returns `409` for a duplicate, or after the client reads the record.

## MERGE and method translation

The `MERGE` method is the OData name for a partial update and an alias of `PATCH` if `AllowedMethods` contains it. Stored procedures receive `@Method` as `PATCH` for both. The OpenAPI document declares `MERGE` under `additionalOperations`.

Proxy endpoints translate methods for backends that expect other verbs (e.g. classic OData services expecting `MERGE`):

```json
{
  "HttpMethodTranslation": "PUT:MERGE,POST:CREATE"
}
```

Translation targets: `GET`, `POST`, `PUT`, `DELETE`, `PATCH`, `MERGE`, `HEAD`, `OPTIONS`, `QUERY`. Configuration: [Entity configuration](/reference/entity-config).

## Related topics

- [Entity Configuration](/reference/entity-config)
- [OData](/reference/odata)
- [SQL Endpoints](/guide/endpoints-sql)
- [Headers](/reference/headers)
