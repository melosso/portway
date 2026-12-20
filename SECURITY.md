# Security policy

Portway is a self-hosted API gateway. Follow the [security guide](https://melosso.github.io/portway/guide/security) before you expose an instance to the internet.

## Supported versions

Security fixes are released for the latest version only.

## Report a vulnerability

Do not open a public issue. Use [private vulnerability reporting](https://github.com/melosso/portway/security/advisories/new) or email [security@melosso.com](mailto:security@melosso.com). Include the version, the steps to reproduce, the impact and the relevant settings without secrets.

Reports are answered on a best-effort basis. Researchers who keep the details private until a fix is released are credited in the release notes.

## In scope

- Access to an endpoint, environment or tenant outside the scope of the token
- Access to the console without the required sign-in or role
- Bypass of webhook verification or the network access policy
- Exposure of tokens, connection strings or stored secrets
- Injection through OData queries, request bodies, webhooks, file paths or MCP tool calls
- Malicious code in the repository, a release or the container image

## Out of scope

- Attacks that require access to the server, the configuration files or the encryption key
- Data returned by an endpoint to a token with access to that endpoint
- Instances exposed to the internet against the security guide
- Malware or extensions in the browser of a user
