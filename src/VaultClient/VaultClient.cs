using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Vault;

/// <summary>Manages a Vault connection and the KV v2 operations for its configured mount.</summary>
public sealed class VaultClient : IVaultClient
{
    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly Uri address;
    private readonly IVaultTokenSource tokens;
    private readonly AppRoleTokenSource? ownedAppRole;
    private readonly VaultKvClient kv;
    private readonly int maxResponseBytes;
    private int disposed;

    public VaultClient(VaultClientSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        address = settings.Address;
        maxResponseBytes = settings.MaxResponseBytes;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResponseBytes);
        if (!VaultKvClient.IsValidPath(settings.Mount))
            throw new ArgumentException("Invalid Vault mount.", nameof(settings));

        if (settings.HttpClient is { } supplied)
        {
            if (VaultEndpoint.GetAddress(supplied) != address)
                throw new ArgumentException("The HTTP client must use the configured Vault address.", nameof(settings));
            if (settings.Timeout.HasValue)
                throw new ArgumentException("Configure the timeout on the supplied HTTP client.", nameof(settings));
            http = supplied;
        }
        else
        {
            http = VaultHttpClient.Create(address);
            ownsHttp = true;
        }

        try
        {
            if (settings.Timeout is { } timeout)
                http.Timeout = timeout;
            if (settings.AppRole is { } authentication)
            {
                ownedAppRole = new AppRoleTokenSource(http,
                    new AppRoleOptions(authentication.RoleId, authentication.Mount), authentication.Credentials,
                    maxResponseBytes: maxResponseBytes);
            }
            tokens = ownedAppRole ?? settings.TokenSource!;
            kv = new VaultKvClient(http, tokens, settings.Mount, maxResponseBytes);
            if (kv.Address != address)
                throw new ArgumentException("The HTTP client address changed during initialization.", nameof(settings));
        }
        catch
        {
            try
            {
                if (ownedAppRole is not null)
                    ownedAppRole.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            finally
            {
                if (ownsHttp)
                    http.Dispose();
            }
            throw;
        }
    }

    private VaultKvClient Kv
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            return kv;
        }
    }

    public Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken cancellationToken = default) =>
        Kv.ListAsync(path, cancellationToken);

    public Task<VaultKvSecret?> ReadAsync(string path, CancellationToken cancellationToken = default) =>
        Kv.ReadAsync(path, cancellationToken);

    public Task<VaultKvMetadata?> ReadMetadataAsync(string path, CancellationToken cancellationToken = default) =>
        Kv.ReadMetadataAsync(path, cancellationToken);

    public Task<int?> ReadVersionAsync(string path, CancellationToken cancellationToken = default) =>
        Kv.ReadVersionAsync(path, cancellationToken);

    [RequiresDynamicCode("Use the JsonElement or JsonTypeInfo overload when compiling for Native AOT.")]
    [RequiresUnreferencedCode("Use the JsonElement or JsonTypeInfo overload when trimming.")]
    public Task<int> WriteAsync(string path, object values, int? expectedVersion = null,
        CancellationToken cancellationToken = default) => Kv.WriteAsync(path, values, expectedVersion, cancellationToken);

    public Task<int> WriteAsync<T>(string path, T values, int? expectedVersion, JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken) => Kv.WriteAsync(path, values, expectedVersion, jsonTypeInfo, cancellationToken);

    public Task<int> WriteAsync(string path, JsonElement values, int? expectedVersion = null,
        CancellationToken cancellationToken = default) => Kv.WriteAsync(path, values, expectedVersion, cancellationToken);

    public Task DeleteAsync(string path, CancellationToken cancellationToken = default) =>
        Kv.DeleteAsync(path, cancellationToken);

    public VaultAuthenticationStatus? GetStatus()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        return (tokens as AppRoleTokenSource)?.GetStatus();
    }

    public async Task<bool> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (tokens is AppRoleTokenSource appRole)
            return await appRole.CheckHealthAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var token = await tokens.GetTokenAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsControl))
                return false;
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "v1/auth/token/lookup-self"));
            request.Headers.Add("X-Vault-Token", token);
            using var response = await VaultHttpResponse.SendAsync(http, request, maxResponseBytes, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
                && tokens is IVaultTokenRejectionHandler observer)
                await observer.ObserveRejectionAsync(token, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (VaultAuthenticationException) { return false; }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        try
        {
            if (ownedAppRole is not null)
                await ownedAppRole.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (ownsHttp)
                http.Dispose();
        }
    }
}
