namespace VaultClient;

/// <summary>Supplies a SecretID using a caller-provided asynchronous function.</summary>
public sealed class DelegateAppRoleSecretIdSource : IAppRoleSecretIdSource
{
    private readonly Func<CancellationToken, ValueTask<string>> getSecretId;

    public DelegateAppRoleSecretIdSource(Func<CancellationToken, ValueTask<string>> getSecretId)
    {
        ArgumentNullException.ThrowIfNull(getSecretId);
        this.getSecretId = getSecretId;
    }

    public ValueTask<string> GetSecretIdAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return getSecretId(cancellationToken);
    }
}
