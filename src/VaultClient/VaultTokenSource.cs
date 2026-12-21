namespace VaultClient;

public sealed class VaultTokenSource(string token) : IVaultTokenSource
{
    public ValueTask<string> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(token);
    }
}
