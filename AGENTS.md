# Rules for coding agents in this repository

## Commands

```bash
dotnet restore VaultClient.sln
dotnet build VaultClient.sln -c Release
dotnet run --project test/VaultClient.Tests -c Release --no-build
test/run-vault-lab.sh
dotnet publish test/VaultClient.NativeAot -c Release -o test/VaultClient.NativeAot/bin/native
test/VaultClient.NativeAot/bin/native/VaultClient.NativeAot
test/run-vault-lab.sh test/VaultClient.NativeAot/bin/native/VaultClient.NativeAot
dotnet pack src/VaultClient/VaultClient.csproj -c Release
```

Run the relevant tests while iterating. Validate the affected managed and Native AOT paths before completing a behavior change. The Vault integration script requires Docker and starts a disposable local instance.

## Layout

- `src/VaultClient/`: public client, settings, authentication, KV v2 operations and HTTP transport.
- `src/VaultClient/Configuration/`: `IConfiguration` integration, configuration snapshots and optional refresh.
- `test/VaultClient.Testing/`: shared scenarios used by the managed and Native AOT test executables.
- `test/VaultClient.Tests/`: managed compatibility tests.
- `test/VaultClient.NativeAot/`: Native AOT test executable.
- `.github/workflows/ci.yml`: build, tests and tag-triggered NuGet publication.

## Rules

- Keep the SDK generic and its public API consistent with the `Vault` namespace and `VaultClient` package.
- Preserve caller ownership of supplied transport and credential providers. Dispose resources created by the SDK.
- Preserve authentication lifecycle, configurable resource limits and complete configuration snapshots on refresh failures.
- Keep public APIs compatible within the versioning policy in [CONTRIBUTING.md](CONTRIBUTING.md).
- Use AOT-compatible APIs and source-generated JSON metadata where applicable. Exercise changed behavior in the shared test scenarios.
- Use isolated fixtures and disposable Vault instances for tests. Keep production credentials, secret values and deployment details out of code, logs, documentation and test data.
- Keep changes focused. Reuse existing implementation paths and keep public examples compilable.
- Declare the release version in `Directory.Build.props`. Update it when preparing a release, following [Semantic Versioning](https://semver.org/).
- Keep unrelated work intact and exclude build outputs and temporary debugging artifacts from commits.
- Push, tag and publish releases only when requested.
