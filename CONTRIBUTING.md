# Contributing

- **Questions, bugs and feature requests:** search the [issues](https://github.com/melosso/portway/issues), then [open one](https://github.com/melosso/portway/issues/new/choose). Include the version, the platform and the steps to reproduce. Remove secrets.
- **Vulnerabilities:** do not open an issue. Follow the [security policy](SECURITY.md).
- **Code:** add tests for every feature and fix. Contributions must be your own work and are provided under the [project license](LICENSE).

## Run locally

Portway includes sample endpoints with a local test backend (Docker required):

```bash
docker compose -f Source/Upstream/docker-compose.yml up -d
(trap 'kill 0' EXIT; dotnet run --project Source/Upstream & dotnet run --project Source/PortwayApi)
```

Ctrl+C stops the gateway and the test backend.

## Before a pull request

Close the local environment, then run the build, the tests and the formatter:

```bash
dotnet build portwayapi.slnx
(cd Source && dotnet test --solution ../portwayapi.slnx)
npx prettier@3 --check "Source/PortwayApi/wwwroot/**/*.js"
```
