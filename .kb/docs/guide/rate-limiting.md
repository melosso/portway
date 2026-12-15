---
title: Rate Limiting
description: "Control request volume per IP address and per authentication token"
---

# Rate Limiting

Rate limiting is enabled by default and applies two limits in sequence: per IP address on all traffic, then per token on requests with a Bearer token. Both use a token bucket with continuous refill: each request takes one token from the client's bucket, and bursts are accepted while the average rate stays within the limit.

Rate limiting runs before token authentication. Invalid tokens consume from their bucket; floods of bad credentials do not reach token verification.

## Configuration

```json
{
  "RateLimiting": {
    "Enabled": true,
    "IpLimit": 100,
    "IpWindowSeconds": 60,
    "TokenLimit": 1000,
    "TokenWindowSeconds": 60,
    "Provider": "Memory"
  }
}
```

| Field | Description | Default |
|---|---|---|
| `Enabled` | Enable or disable rate limiting globally | `true` |
| `IpLimit` | Maximum requests per IP per window | `100` |
| `IpWindowSeconds` | Window duration in seconds for IP limits | `60` |
| `TokenLimit` | Maximum requests per token per window | `1000` |
| `TokenWindowSeconds` | Window duration in seconds for token limits | `60` |
| `Provider` | Bucket storage backend, `Memory` or `Redis` | `Memory` |
| `Redis:ConnectionString` | Connection string for the Redis store | none |

The `Memory` store stores bucket state in process memory. With a load balancer and several instances, limits apply per instance.

## Per-token limits

A per-token limit overrides `TokenLimit`, e.g. `5000` per `60` seconds for a bulk integration or `10` per minute for a third party. The limit is set in the token create or edit drawer under **Access Tokens**; an empty field uses the global limit. Changes apply within about 30 seconds without a restart and are recorded in the token's audit log.

Token API fields:

```json
{
  "username": "partner-sync",
  "rate_limit_requests": 5000,
  "rate_limit_window_seconds": 60
}
```

## Distributed deployments with Redis

::: remark
The Redis store requires Redis 5 or later.
:::

The Redis store shares bucket state across instances:

```json
{
  "RateLimiting": {
    "Provider": "Redis",
    "Redis": {
      "ConnectionString": "localhost:6379"
    }
  }
}
```

An empty `Redis:ConnectionString` reuses the [caching](/reference/caching) connection string. Buckets are evaluated atomically on the Redis server, with the Redis server clock. When Redis is unreachable, the in-memory store is used with per-instance limits.

## Rate limit response


```http
HTTP/1.1 429 Too Many Requests
Content-Type: application/problem+json
Retry-After: 45
RateLimit-Policy: "token";q=100;w=60
RateLimit: "token";r=0;t=45
X-RateLimit-Limit: 100
X-RateLimit-Remaining: 0
X-RateLimit-Reset: 1616161616
X-RateLimit-Resource: token

{
  "type": "about:blank",
  "title": "Too Many Requests",
  "status": 429,
  "detail": "Too many requests",
  "success": false,
  "error": "Too many requests",
  "retrytime": "2024-03-07T12:34:56Z"
}
```

`Retry-After` is the wait in seconds; `retrytime` is the same moment as an ISO timestamp. Clients retry after `Retry-After`. Successful responses also include `RateLimit` and `RateLimit-Policy`. The `X-RateLimit-*` headers are deprecated. Header reference: [Headers](/reference/headers).

An IP address that exceeds its bucket is blocked for the full window. For a token, the block duration doubles with each consecutive violation after the third, up to one hour.

## Observing the limiter

The console dashboard's Rate Limiting card displays the active store, the limits and blocked IP addresses and tokens. JSON: `/_/api/ratelimits`.

## Troubleshooting

| Symptom | Resolution |
|---|---|
| Legitimate clients receive `429` | Raise `IpLimit`, or give the affected token its own limit. |
| No rate limiting | Check `"Enabled": true` and restart. |
| Limits reset | The `Memory` store resets on restart; the Redis store retains state. |

Rate limit events are logged at `Warning`:

```
Token rate limit exceeded for abcd...wxyz - Attempt 2
IP 192.168.1.100 has exceeded rate limit, blocking for 60s
```

Debug logging: [Log levels](/guide/monitoring#log-levels).
