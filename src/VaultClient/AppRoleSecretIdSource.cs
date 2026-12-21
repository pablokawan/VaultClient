namespace VaultClient;

/// <summary>Supplies an existing SecretID for AppRole authentication.</summary>
public sealed class AppRoleSecretIdSource : IAppRoleSecretIdSource
{
    private readonly string secretId;

    public AppRoleSecretIdSource(string secretId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secretId);
        this.secretId = secretId;
    }

    public ValueTask<string> GetSecretIdAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(secretId);
    }
}
