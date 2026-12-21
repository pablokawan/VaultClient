# VaultClient

[![Build](https://github.com/pablokawan/VaultClient/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/pablokawan/VaultClient/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/github/v/release/pablokawan/VaultClient?label=NuGet)](https://github.com/pablokawan/VaultClient/releases/latest)

A lightweight, cross-platform .NET library for HashiCorp Vault, designed for applications that need secure access to secrets, automatic token lifecycle management and dynamic configuration.

## Features

- AppRole authentication and automatic token renewal with application-defined credential sources.
- Authentication health and session status.
- KV v2 reads, listing, metadata, compare-and-set writes and soft deletion.
- Integration with Microsoft.Extensions.Configuration, with optional periodic refresh and retention of the last successful snapshot.
- Asynchronous operations with cancellation support.

## Getting started

VaultClient targets .NET 8 and later, including Native AOT applications, and exposes its API through the `Vault` namespace.

### Installation

Download the `.nupkg` from [GitHub Releases](https://github.com/pablokawan/VaultClient/releases/latest) and use it from a local NuGet source. Packages are also published to the [GitHub NuGet registry](https://nuget.pkg.github.com/pablokawan/index.json), which requires authentication as described in the [GitHub Packages documentation](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-nuget-registry).

To build the package from source:

```bash
dotnet pack src/VaultClient/VaultClient.csproj -c Release
```

### Token authentication

Use a Vault-issued access token with permission to read the requested secret. In this example, the application obtains the token from the `VAULT_TOKEN` environment variable.

```csharp
using Vault;

var token = Environment.GetEnvironmentVariable("VAULT_TOKEN")
    ?? throw new InvalidOperationException("VAULT_TOKEN is required.");

var settings = new VaultClientSettings("https://vault.example.com",
    new VaultTokenSource(token));

await using IVaultClient vault = new VaultClient(settings);

var secret = await vault.ReadAsync("sample/settings");
```

### AppRole authentication

Set `VAULT_ROLE_ID` and `VAULT_SECRET_ID` to the credentials supplied for your AppRole.

```csharp
using Vault;

var roleId = Environment.GetEnvironmentVariable("VAULT_ROLE_ID")
    ?? throw new InvalidOperationException("VAULT_ROLE_ID is required.");

var secretId = Environment.GetEnvironmentVariable("VAULT_SECRET_ID")
    ?? throw new InvalidOperationException("VAULT_SECRET_ID is required.");

var authentication = new AppRoleAuthentication(roleId, secretId);

var settings = new VaultClientSettings("https://vault.example.com", authentication);

await using IVaultClient vault = new VaultClient(settings);

var secret = await vault.ReadAsync("sample/settings");
```

Supply the address and credentials through your application's approved configuration. The direct constructor is intended for a SecretID that can be reused. For application-defined credential retrieval, pass an `IAppRoleSecretIdSource` to `AppRoleAuthentication`. When a fresh credential is required for each login, use `DelegateAppRoleSecretIdSource` with your application’s credential retrieval callback. The callback accepts a `CancellationToken` and returns a `ValueTask<string>`. It should honor cancellation and supply a usable credential when a new session is required. AppRole authentication and token renewal are managed by the library.

### Extensibility

The library exposes standard extension points for application-specific security requirements.

| Extension point | Purpose |
| --- | --- |
| `HttpClient` | Supply a custom transport through `VaultClientSettings.HttpClient`. |
| `IVaultTokenSource` | Supply tokens through a custom authentication provider. |
| `IAppRoleSecretIdSource` | Supply credentials for the built-in AppRole token lifecycle, including the provided static and callback sources. |

`VaultClientSettings` centralizes the server address, authentication, KV mount and response limits. The client creates an HTTP transport by default with standard TLS validation and automatic redirects disabled. An application can provide its own `HttpClient` with a matching `BaseAddress` and custom handlers. Set `VaultClientSettings.Timeout` when using the default transport, or configure the timeout on a supplied client.

Reuse an `IVaultClient` throughout the application's lifetime. Dispose the configuration provider before disposing the client. The client disposes the transport and AppRole session it creates internally. The application owns any supplied `HttpClient` and externally supplied credential or token source. The low-level `VaultKvClient` and `AppRoleTokenSource` APIs are also available for applications that need direct control.

### Versioned writes

```csharp
using var values = System.Text.Json.JsonDocument.Parse("""{"Value":"sample"}""");

await vault.WriteAsync("sample/settings", values.RootElement,
    expectedVersion: secret?.Version ?? 0);
```

For Native AOT, write secrets using `JsonElement` or source-generated `JsonTypeInfo<T>`. Use the expected KV version to prevent a concurrent writer from being overwritten. Use version zero for creation. After a failed write, verify the resulting state before retrying.

### Configuration provider

```csharp
using Vault.Configuration;

builder.Configuration.AddVaultConfiguration(vault, "sample",
    reloadInterval: TimeSpan.FromMinutes(5));
```

Objects and arrays are flattened into standard .NET configuration keys. Omit `reloadInterval` for startup-only loading. When enabled, automatic refresh follows the lifetime of the configuration provider.

The provider publishes a new snapshot after a successful refresh and retains the last complete snapshot if a refresh fails. Deleted values are removed after a successful refresh. Configuration values can be consumed through `IConfiguration` and the standard options pattern.

By default, each configuration snapshot is limited to 16 MiB (the combined UTF-8 size of configuration keys and values), and a refresh has a two-minute time limit. Each successful HTTP response is also limited to 16 MiB. For larger configuration sets, adjust the snapshot limit and refresh timeout as needed.

```csharp
builder.Configuration.AddVaultConfiguration(vault, "sample",
    reloadInterval: TimeSpan.FromMinutes(5),
    maxSnapshotBytes: 32 * 1024 * 1024,
    refreshTimeout: TimeSpan.FromMinutes(3));
```

If an individual secret requires a larger response, adjust the client's response limit as well.

```csharp
var settings = new VaultClientSettings("https://vault.example.com",
    new VaultTokenSource(token))
{
    MaxResponseBytes = 32 * 1024 * 1024
};

await using IVaultClient vault = new VaultClient(settings);
```

### Authentication health

```csharp
var status = vault.GetStatus();

bool available = await vault.CheckHealthAsync();
```

The health check verifies the current token with Vault. Session status is available for managed AppRole authentication.

## Security considerations

Use appropriately scoped permissions and trusted TLS endpoints. Keep credentials out of source code, logs, and configuration dumps. Clients bind requests to the validated Vault address supplied at construction. The built-in AppRole source and its KV client must use the same Vault address. When supplying a custom HTTP client, disable automatic redirects and retain certificate validation. Use dedicated read-only paths for configuration whenever possible. Choose bounded configuration subtrees and appropriate HTTP timeouts and response-size limits. Follow the security policies applicable to your application. Ensure that consumers of refreshed configuration can apply changes to derived clients, sessions or caches as appropriate.

## Validation

The test suite covers authentication, token lifecycle, KV v2 operations and configuration refresh using isolated fixtures. The same scenarios are exercised in standard .NET and Native AOT builds.

```bash
dotnet build VaultClient.sln -c Release
dotnet run --project test/VaultClient.Tests
test/run-vault-lab.sh
dotnet publish test/VaultClient.NativeAot -c Release -o test/VaultClient.NativeAot/bin/native
test/VaultClient.NativeAot/bin/native/VaultClient.NativeAot
test/run-vault-lab.sh test/VaultClient.NativeAot/bin/native/VaultClient.NativeAot
```

## Community

- [Contributing and Semantic Versioning](https://github.com/pablokawan/VaultClient/blob/main/CONTRIBUTING.md)
- [Code of Conduct](https://github.com/pablokawan/VaultClient/blob/main/CODE_OF_CONDUCT.md)
- [Security policy](https://github.com/pablokawan/VaultClient/blob/main/SECURITY.md)
- [Support](https://github.com/pablokawan/VaultClient/blob/main/SUPPORT.md)

## License

[MIT](LICENSE).
