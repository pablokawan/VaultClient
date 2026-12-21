using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace VaultClient.Configuration;

/// <summary>Loads a KV v2 subtree into a configuration snapshot.</summary>
public sealed class VaultConfigurationSource : IConfigurationSource
{
    public required VaultKvClient Client { get; init; }
    public required string Path { get; init; }
    public TimeSpan? ReloadInterval { get; init; }
    public ILogger? Logger { get; init; }

    public IConfigurationProvider Build(IConfigurationBuilder builder) =>
        new VaultConfigurationProvider(Client, Path, Logger, ReloadInterval);
}

public static class VaultConfigurationExtensions
{
    /// <summary>Adds Vault configuration with optional automatic periodic refresh.</summary>
    public static IConfigurationBuilder AddVaultConfiguration(
        this IConfigurationBuilder builder, VaultKvClient client, string path,
        TimeSpan? reloadInterval = null, ILogger? logger = null)
    {
        return builder.Add(new VaultConfigurationSource
        {
            Client = client,
            Path = path,
            ReloadInterval = reloadInterval,
            Logger = logger
        });
    }
}
