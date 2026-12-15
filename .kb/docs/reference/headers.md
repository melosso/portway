---
title: HTTP Headers
description: "Request and response headers Portway reads or writes: authentication, tenants, forwarding, security, rate limiting, caching and compression"
---

# HTTP Headers

## Request headers

| Header | Required | Description |
|---|---|---|
| `Authorization` | Yes, except `/health`, `/health/live` and the Prometheus path | `Bearer <token>` |
| `Content-Type` | With a body | `application/json` for SQL and webhook endpoints; proxy endpoints accept any type |
| `Accept` | No | Response format for content negotiation |
| `Accept-Encoding` | No | `br` or `gzip` response compression |
| `If-None-Match` | No | ETag revalidation |
| `If-Match` | No | `ETag` from a previous GET. A change runs only while the record is unchanged; otherwise `412` ([Retrying writes](/reference/http-methods#retrying-writes)) |
| `Idempotency-Key` | No | Unique key on `POST`, `PATCH` and `MERGE`. A retry with the same key returns the first response ([Retrying writes](/reference/http-methods#retrying-writes)) |
| Tenant headers | On endpoints with `Tenancy` | Header names from the endpoint's `Tenancy` ([Tenant headers](/guide/tenant-headers)) |

## Proxy forwarding

Client headers are forwarded to proxy upstreams, except:

| Headers | Behaviour |
|---|---|
| `Host`, `Connection`, `Keep-Alive`, `Proxy-Authenticate`, `Proxy-Authorization`, `TE`, `Trailers`, `Transfer-Encoding`, `Upgrade` | Not forwarded (hop-by-hop) |
| `X-Forwarded-For`, `X-Forwarded-Host`, `X-Forwarded-Proto`, `X-Forwarded-Port`, `X-Real-IP`, `X-Original-For`, `Forwarded` | Not forwarded; `X-Forwarded-For` is set from the verified client address |
| `Content-Length` | Recomputed |
| `If-Match`, `If-None-Match` | Not forwarded; Portway checks both against its own `ETag` |
| Environment `Headers` and endpoint `HttpMethodAppendHeaders` | Configured value replaces the client value |
| Tenant headers | Inbound header removed; the upstream header is set to the tenant value |

Environment headers: [Environments](/guide/environments#environment-settings).

The proxy response's `Server`, `X-Powered-By`, `X-AspNet-Version` and `X-AspNetMvc-Version` headers are removed.

## Security headers

| Header | Value |
|---|---|
| `X-Content-Type-Options` | `nosniff` |
| `X-Frame-Options` | `DENY` |
| `Strict-Transport-Security` | `max-age=31536000; includeSubDomains` (HTTPS) |
| `Referrer-Policy` | `strict-origin-when-cross-origin` |
| `Permissions-Policy` | `geolocation=(), camera=(), microphone=(), payment=()` |
| `Content-Security-Policy` | `default-src 'self'; object-src 'none'; frame-ancestors 'none'; ...` |

Responses under `/_` also include `Cross-Origin-Opener-Policy: same-origin` and `Cross-Origin-Resource-Policy: same-origin`.

## Rate limiting headers

| Header | Description | Example |
|---|---|---|
| `RateLimit-Policy` | Limit that applies (`ip` or `token`), requests per window (`q`) and window in seconds (`w`) | `"token";q=100;w=60` |
| `RateLimit` | Remaining requests (`r`) and seconds until the limit is full again (`t`) | `"token";r=95;t=3` |
| `X-RateLimit-Limit` | Requests per window | `100` |
| `X-RateLimit-Remaining` | Remaining requests | `95` |
| `X-RateLimit-Reset` | Unix time of full replenishment | `1616161616` |
| `X-RateLimit-Resource` | Limit that produced the values: `ip` or `token` | `token` |
| `X-RateLimit-Used` | Requests used in the window | `5` |
| `Retry-After` | Seconds until retry; Sent with `429` | `60` |

The `X-RateLimit-*` headers are deprecated and removed in a later release. Read `RateLimit` and `RateLimit-Policy` instead.

## Caching headers

Successful `GET` responses under `/api` include a strong `ETag` computed from the body. A matching `If-None-Match` returns `304 Not Modified` without a body:

```http
GET /api/prod/Products?$top=10
If-None-Match: "33a64df551425fcc55e4d42a148795d9f25f89d4..."

HTTP/1.1 304 Not Modified
```

Authenticated responses include `Cache-Control: private, no-cache` and `Vary: Authorization`, plus the endpoint's tenant headers (e.g. `Vary: Authorization, X-Company-Id`). Clients revalidate each read with the `ETag`. A proxy upstream `Cache-Control` value is returned with `public` changed to `private` ([Caching](/reference/caching#client-caching)).

## Compression

Responses are compressed with Brotli (`br`) or Gzip (`gzip`) according to `Accept-Encoding`, also over HTTPS.

## CORS

Outside Development, Portway allows cross-origin requests from `Console:CorsOrigins`, with any method and header and with credentials. Browser clients can read `ETag`, `Location`, `Retry-After`, the rate limiting headers, `Deprecation`, `Sunset` and `Link`. Without configured origins, cross-origin requests are refused. In Development, any origin is allowed.

## Related topics

- [Authentication](/reference/api-auth)
- [Rate Limiting](/guide/rate-limiting)
- [Environment Settings](/reference/environment-settings)
- [Security](/guide/security)
