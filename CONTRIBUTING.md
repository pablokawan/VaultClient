# Contributing to VaultClient

Contributions are welcome. By submitting a contribution, you agree to make it available under the project's [MIT License](LICENSE). Please follow the [Code of Conduct](CODE_OF_CONDUCT.md).

## Before you write code

Search existing [issues](https://github.com/pablokawan/VaultClient/issues) and pull requests. For substantial changes, open an issue describing the use case and intended API so that the design can be discussed early.

Keep the library focused on Vault integration, with simple defaults and extension points for application-specific requirements. Preserve public API behavior, configurable limits, secure transport defaults and Native AOT compatibility.

## Development and testing

Use the .NET 8 SDK or later. Docker is required for the disposable Vault integration tests.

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

Run the directly affected tests as you develop. Add or update regression coverage for changes in behavior. Shared scenarios should run in managed and Native AOT builds. The GitHub Actions workflow runs the full suite and builds the package.

## Pull requests

- Keep changes focused on the problem and describe the intended behavior.
- Include tests or validation results and update documentation for changes to public APIs.
- Preserve existing consumers' behavior and explain any compatibility changes.
- Keep credentials, sensitive information and environment-specific details out of the contribution.
- AI-assisted contributions are welcome. Review and test the changes and take responsibility for their correctness. Coding agents should follow [AGENTS.md](AGENTS.md).

Report bugs and questions through the channels described in [SUPPORT.md](SUPPORT.md). Report vulnerabilities privately following [SECURITY.md](SECURITY.md).

## Semantic Versioning

VaultClient follows [Semantic Versioning 2.0.0](https://semver.org/) for the NuGet package and GitHub releases.

| Version | When to increment |
| --- | --- |
| `MAJOR` | Incompatible public API or behavior changes after `1.0.0`. |
| `MINOR` | Backward-compatible functionality and improvements. |
| `PATCH` | Backward-compatible bug fixes, including security fixes. |

During initial development (`0.y.z`), public APIs may evolve. We use a minor increment for features or incompatible changes and explicitly document any breaking changes. Patch releases are intended to be compatible with the preceding release in the same minor series.

Pre-release versions use SemVer identifiers, for example `0.2.0-alpha.1`, `0.2.0-beta.1` and `1.0.0-rc.1`. Use lowercase labels for published pre-releases because NuGet package identities are case-insensitive. Build metadata may identify internal builds, but published release tags omit it because NuGet does not use it to distinguish package versions.

## Releases

Maintainers prepare releases as follows:

1. Review changes since the previous release and determine the SemVer increment.
2. Update `VersionPrefix` in `Directory.Build.props` to `MAJOR.MINOR.PATCH`. For a pre-release, set `VersionSuffix` to the applicable label, such as `rc.1`; clear the suffix for a stable release.
3. Complete the pull request review and CI checks on `main`.
4. Create the matching `vMAJOR.MINOR.PATCH` or `vMAJOR.MINOR.PATCH-label` tag on the approved commit and push the tag when publication is intended.
5. The [release workflow](.github/workflows/ci.yml) reruns CI, verifies the tag against the project version, builds the NuGet package, publishes it to GitHub Packages and attaches it to the corresponding GitHub release. Pre-release tags create GitHub pre-releases.
6. Verify the published version, package download and release notes. Document breaking changes and migration steps when applicable.

Published versions and their tags are immutable. Release corrections use a new version. [GitHub Releases](https://github.com/pablokawan/VaultClient/releases) contains the release history and package downloads.
