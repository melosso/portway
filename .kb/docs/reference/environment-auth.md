---
title: Environment Authentication
description: "Per-environment authentication methods that augment or replace the global Portway token system"
---

# Environment Authentication

An environment's `settings.json` can define ApiKey, Basic, Bearer, JWT, HMACv2 and HMAC authentication. The methods apply alongside Portway tokens, or replace them with `OverrideGlobalToken`. A request is authorized when it satisfies any defined method. Plaintext `Value` and `Secret` fields are encrypted (`PWENC:`) at the next start.

## Configuration

The `Authentication` object in `/environments/[EnvironmentName]/settings.json`:

```json
{
  "Authentication": {
    "Enabled": true,
    "OverrideGlobalToken": false,
    "Methods": [
      {
        "Type": "ApiKey",
        "Name": "X-API-Key",
        "Value": "${secret:ENV-API-KEY}",
        "In": "Header",
        "AllowedEndpoints": ["CRM/*", "Inventory/Products"]
      }
    ]
  }
}
```

| Property | Type | Default | Description |
|----------|------|---------|-------------
| `Enabled` | boolean | `false` | Enables the methods for this environment |
| `OverrideGlobalToken` | boolean | `false` | `true` rejects Portway tokens in this environment |
| `Methods` | array | `[]` | Authentication methods |

Each method accepts `AllowedEndpoints`, a list of endpoint patterns in the token scope format: `*`, an exact endpoint name, or a prefix ending in `*`. A request outside the list returns `403`, the same response as a missing endpoint. A method without `AllowedEndpoints` has access to every endpoint in the environment, and startup logs one warning per environment. `Value`, `Secret` and `ClientSecret` accept a [secret reference](/reference/secrets#secret-store). Basic and Bearer refuse an empty configured value.

## Supported authentication methods

### ApiKey

Static value in a header, query parameter or cookie.

| Property | Description |
|----------|-------------|
| `Type`| `ApiKey` |
| `Name`| Header, parameter or cookie name (e.g. `X-API-Key`) |
| `Value`| Key value (encrypted at rest) |
| `In`| `Header` (default), `Query` or `Cookie` |

### Basic

HTTP Basic authentication.

| Property | Description |
|----------|-------------|
| `Type`| `Basic` |
| `Name`| Username |
| `Value`| Password (encrypted at rest) |

### Bearer

Static token in `Authorization: Bearer <token>`.

| Property | Description |
|----------|-------------|
| `Type`| `Bearer` |
| `Value` | Token (encrypted at rest) |

### JWT

JWT validation of signature, issuer and audience.

| Property | Description |
|----------|-------------|
| `Type`| `JWT` |
| `Issuer` | Expected `iss` claim (optional) |
| `Audience` | Expected `aud` claim (optional) |
| `Secret` | Symmetric key for HMAC algorithms such as HS256 (encrypted at rest) |
| `PublicKey`| RSA public key in PEM format for asymmetric algorithms such as RS256 |
| `Algorithm`| Expected signature algorithm, e.g. `HS256` |

### HMACv2

Request signature with a shared secret.

| Property | Description |
|----------|-------------|
| `Type`| `HMACv2` |
| `Name` | Signature header (default `X-Signature`) |
| `Secret`| Shared secret (encrypted at rest) |

:::info HMACv2 Implementation
Requests send `X-Signature` and `X-Timestamp` (Unix seconds). Signature: lowercase hex of `HMACSHA256(Secret, Method + "\n" + Path + Query + "\n" + Timestamp + "\n" + Body)`. `Query` is the raw query string including the leading `?`, or empty. Portway accepts each signature once within 5 minutes of `X-Timestamp`: a retry needs a new timestamp and signature.
:::

The replay check is per instance. Behind a load balancer, a signature is accepted once per instance.

### HMAC (deprecated)

`Type: HMAC` signs `Method + Path + Timestamp + Body`. The signature excludes the query string and accepts replays for 5 minutes. Portway logs a warning at startup for each environment that uses `HMAC`. Use `HMACv2`.

## Global token fallback

With `OverrideGlobalToken: false`:

1. Environment methods are checked; a match authorizes the request.
2. Otherwise the Portway Bearer token is checked.
3. Without either, the response is `401`.

With `OverrideGlobalToken: true`, only the environment methods are accepted.

An environment whose `settings.json` fails to load or decrypt, or whose referenced secret is missing, returns a generic `500`. It does not fall back to Portway tokens. If a changed `settings.json` fails to parse: Portway uses the last valid configuration.

Requests authorized by environment methods have no Portway token and are refused on endpoints with [tenant headers](/guide/tenant-headers).

## Security notes

Use random ApiKey and HMAC secrets. Header, query and cookie credentials require HTTPS.

## Related topics

- [Environment Settings](/reference/environment-settings)
- [API Authentication](/reference/api-auth)
- [Security Guide](/guide/security)
