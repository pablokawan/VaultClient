# VaultClient

[![Build](https://github.com/pablokawan/VaultClient/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/pablokawan/VaultClient/actions/workflows/ci.yml)

A lightweight, cross-platform .NET library for HashiCorp Vault, designed for applications that need secure access to secrets, automatic token lifecycle management and dynamic configuration.

## Features

- AppRole authentication and automatic token renewal with application-defined credential sources.
- Authentication health and session status.
- KV v2 reads, listing, metadata, compare-and-set writes and soft deletion.
- Integration with Microsoft.Extensions.Configuration, with optional periodic refresh and retention of the last successful snapshot.
- Asynchronous operations with cancellation support.

## Getting started

VaultClient targets .NET 8 and later, including Native AOT applications. The package is currently built from source.

```bash
dotnet pack src/VaultClient/VaultClient.csproj -c Release
```

### Token authentication

```csharp
using VaultClient;

using var http = VaultHttpClient.Create(new Uri("https://vault.example.com"));

var vault = new VaultKvClient(http, new VaultTokenSource(token));
var secret = await vault.ReadAsync("sample/settings");
```

### AppRole authentication

```csharp
using VaultClient;

using var http = VaultHttpClient.Create(new Uri("https://vault.example.com"));

await using var authentication = new AppRoleTokenSource(http,
    new AppRoleOptions(roleId), new AppRoleSecretIdSource(secretId));

var vault = new VaultKvClient(http, authentication);
var secret = await vault.ReadAsync("sample/settings");
```

Supply the address and credentials through your application's approved configuration. Use `AppRoleSecretIdSource` when the supplied credential is valid for reuse. When a fresh credential is required for each login, pass a callback using `DelegateAppRoleSecretIdSource`.

```csharp
await using var authentication = new AppRoleTokenSource(http,
    new AppRoleOptions(roleId), new DelegateAppRoleSecretIdSource(getSecretIdAsync));
```

The callback accepts a `CancellationToken` and returns a `ValueTask<string>`. It should honor cancellation and supply a usable credential when a new session is required. AppRole authentication and token renewal are managed by the library.

### Extensibility

The library exposes standard extension points for application-specific security requirements.

| Extension point | Purpose |
| --- | --- |
| `HttpClient` | Configure transport using the application's HTTP client and handlers, or use `VaultHttpClient`. |
| `IVaultTokenSource` | Supply tokens through a custom authentication provider. |
| `IAppRoleSecretIdSource` | Supply credentials for the built-in AppRole token lifecycle, including the provided static and callback sources. |

Consumers own the lifecycle and configuration of their transport and credential providers. Reuse a long-lived HTTP client and dispose the authentication source and configuration provider during shutdown. `VaultHttpClient.Create` uses the platform TLS validation and disables automatic redirects. The AppRole credential source is called when a new authentication session is required.

### Versioned writes

```csharp
using var values = System.Text.Json.JsonDocument.Parse("""{"Value":"sample"}""");

await vault.WriteAsync("sample/settings", values.RootElement,
    expectedVersion: secret?.Version ?? 0);
```

For Native AOT, write secrets using `JsonElement` or source-generated `JsonTypeInfo<T>`. Use the expected KV version to prevent a concurrent writer from being overwritten. Use version zero for creation. After a failed write, verify the resulting state before retrying.

### Configuration provider

```csharp
using VaultClient.Configuration;

builder.Configuration.AddVaultConfiguration(vault, "sample",
    reloadInterval: TimeSpan.FromMinutes(5));
```

Objects and arrays are flattened into standard .NET configuration keys. Omit `reloadInterval` for startup-only loading. When enabled, automatic refresh follows the lifetime of the configuration provider.

The provider publishes a new snapshot after a successful refresh and retains the last complete snapshot if a refresh fails. Deleted values are removed after a successful refresh. Configuration values can be consumed through `IConfiguration` and the standard options pattern.

### Authentication health

```csharp
var status = authentication.GetStatus();

bool available = await authentication.CheckHealthAsync();
```

These APIs provide health and session status information for applications using `AppRoleTokenSource`.

## Security considerations

Use appropriately scoped permissions and trusted TLS endpoints. Keep credentials out of source code, logs, and configuration dumps. Disable automatic redirects on authenticated HTTP clients and retain certificate validation. Use dedicated read-only paths for configuration whenever possible. Choose bounded configuration subtrees and appropriate HTTP timeouts and response-size limits. Follow the security policies applicable to your application. Ensure that consumers of refreshed configuration can apply changes to derived clients, sessions or caches as appropriate.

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

## License

[MIT](LICENSE).
