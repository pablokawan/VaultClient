using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Vault.Configuration;

/// <summary>Loads a KV v2 subtree into a configuration snapshot.</summary>
public sealed class VaultConfigurationSource : IConfigurationSource
{
    public required IVaultKvClient Client { get; init; }
    public required string Path { get; init; }
    public TimeSpan? ReloadInterval { get; init; }
    public ILogger? Logger { get; init; }
    public long MaxSnapshotBytes { get; init; } = VaultConfigurationProvider.DefaultMaxSnapshotBytes;
    public TimeSpan? RefreshTimeout { get; init; }

    public IConfigurationProvider Build(IConfigurationBuilder builder) =>
        new VaultConfigurationProvider(Client, Path, Logger, ReloadInterval, MaxSnapshotBytes, RefreshTimeout);
}

public static class VaultConfigurationExtensions
{
    /// <summary>Adds Vault configuration with optional automatic periodic refresh.</summary>
    public static IConfigurationBuilder AddVaultConfiguration(
        this IConfigurationBuilder builder, IVaultKvClient client, string path,
        TimeSpan? reloadInterval = null, ILogger? logger = null,
        long maxSnapshotBytes = VaultConfigurationProvider.DefaultMaxSnapshotBytes,
        TimeSpan? refreshTimeout = null)
    {
        return builder.Add(new VaultConfigurationSource
        {
            Client = client,
            Path = path,
            ReloadInterval = reloadInterval,
            Logger = logger,
            MaxSnapshotBytes = maxSnapshotBytes,
            RefreshTimeout = refreshTimeout
        });
    }
}
