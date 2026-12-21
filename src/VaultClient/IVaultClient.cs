using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Vault;

/// <summary>KV v2 operations on a configured Vault mount.</summary>
public interface IVaultKvClient
{
    Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken cancellationToken = default);
    Task<VaultKvSecret?> ReadAsync(string path, CancellationToken cancellationToken = default);
    Task<VaultKvMetadata?> ReadMetadataAsync(string path, CancellationToken cancellationToken = default);
    Task<int?> ReadVersionAsync(string path, CancellationToken cancellationToken = default);

    [RequiresDynamicCode("Use the JsonElement or JsonTypeInfo overload when compiling for Native AOT.")]
    [RequiresUnreferencedCode("Use the JsonElement or JsonTypeInfo overload when trimming.")]
    Task<int> WriteAsync(string path, object values, int? expectedVersion = null,
        CancellationToken cancellationToken = default);

    Task<int> WriteAsync<T>(string path, T values, int? expectedVersion, JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken);

    Task<int> WriteAsync(string path, JsonElement values, int? expectedVersion = null,
        CancellationToken cancellationToken = default);

    Task DeleteAsync(string path, CancellationToken cancellationToken = default);
}

/// <summary>A Vault client with authentication, KV v2 operations and a managed lifetime.</summary>
public interface IVaultClient : IVaultKvClient, IAsyncDisposable
{
    /// <summary>Returns managed AppRole lease information, or null for other token sources.</summary>
    VaultAuthenticationStatus? GetStatus();

    /// <summary>Checks whether Vault recognizes the current authentication session.</summary>
    Task<bool> CheckHealthAsync(CancellationToken cancellationToken = default);
}
