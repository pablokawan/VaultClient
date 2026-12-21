using System.Net;
using System.Text;
using System.Text.Json;

namespace Vault;

public interface IVaultTokenSource
{
    ValueTask<string> GetTokenAsync(CancellationToken cancellationToken = default);
}

public interface IVaultTokenRejectionHandler
{
    ValueTask ObserveRejectionAsync(string token, CancellationToken cancellationToken);
}

/// <summary>Supplies a SecretID when AppRole authentication is required.</summary>
public interface IAppRoleSecretIdSource
{
    /// <summary>Returns a credential, observing cancellation promptly.</summary>
    ValueTask<string> GetSecretIdAsync(CancellationToken cancellationToken);
}

public sealed record AppRoleOptions(string RoleId, string Mount = "approle")
{
    public override string ToString() => $"AppRoleOptions {{ Mount = {Mount} }}";
}

public sealed class VaultAuthenticationException(string message) : Exception(message);

public sealed record VaultAuthenticationStatus(bool Authenticated, bool Renewable, DateTimeOffset? ExpiresAt,
    DateTimeOffset? NextRenewal);

/// <summary>AppRole login and single-flight renewal. The service token is held in memory.</summary>
public sealed class AppRoleTokenSource : IVaultTokenSource, IVaultTokenRejectionHandler, IAsyncDisposable
{
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromSeconds(5);

    private sealed record Session(string Token, DateTimeOffset ExpiresAt, DateTimeOffset RenewAt, bool Renewable);

    private readonly HttpClient http;
    private readonly Uri address;
    private readonly int maxResponseBytes;
    private readonly AppRoleOptions options;
    private readonly IAppRoleSecretIdSource credentials;
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource shutdown = new();
    private readonly TimeProvider time;
    private Session? session;
    private DateTimeOffset retryAt;
    private bool loginStarted;
    private int disposed;
    private readonly Task renewalLoop;

    public AppRoleTokenSource(HttpClient http, AppRoleOptions options, IAppRoleSecretIdSource credentials,
        TimeProvider? timeProvider = null, int maxResponseBytes = VaultHttpClient.DefaultMaxResponseBytes)
    {
        address = VaultEndpoint.GetAddress(http);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResponseBytes);
        if (string.IsNullOrWhiteSpace(options.RoleId) || !IsSegment(options.Mount))
            throw new ArgumentException("Invalid AppRole settings.", nameof(options));
        this.http = http;
        this.maxResponseBytes = maxResponseBytes;
        this.options = options;
        this.credentials = credentials;
        time = timeProvider ?? TimeProvider.System;
        renewalLoop = MaintainAsync(shutdown.Token);
    }

    internal Uri Address => address;

    // Status contains only non-sensitive lease metadata.
    public VaultAuthenticationStatus GetStatus()
    {
        var current = Volatile.Read(ref session);
        return current is null
            ? new(false, false, null, null)
            : new(time.GetUtcNow() < current.ExpiresAt, current.Renewable, current.ExpiresAt, current.RenewAt);
    }

    public async Task<bool> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var token = await GetTokenAsync(cancellationToken).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "v1/auth/token/lookup-self"));
            request.Headers.Add("X-Vault-Token", token);
            using var response = await VaultHttpResponse.SendAsync(http, request, maxResponseBytes, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                await ObserveRejectionAsync(token, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (VaultAuthenticationException) { return false; }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }

    public async ValueTask<string> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown.Token);
        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            loginStarted = true;
            var now = time.GetUtcNow();
            if (session is { } active && now < active.ExpiresAt && now >= active.RenewAt)
                await RefreshAsync(linked.Token).ConfigureAwait(false);

            if (session is null || time.GetUtcNow() >= session.ExpiresAt)
            {
                session = null;
                session = await LoginAsync(linked.Token).ConfigureAwait(false);
            }
            return session.Token;
        }
        finally { gate.Release(); }
    }

    // A secret request can be denied by policy. Verify the token separately before
    // invalidating it, and never automatically replay the original operation.
    public async ValueTask ObserveRejectionAsync(string token, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, shutdown.Token);
        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (session?.Token != token) return;
            await InvalidateRejectedSessionAsync(token, linked.Token).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    // Called under gate. A permission error on another endpoint alone does not prove
    // that an otherwise usable token is invalid.
    private async Task InvalidateRejectedSessionAsync(string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "v1/auth/token/lookup-self"));
        request.Headers.Add("X-Vault-Token", token);
        try
        {
            using var response = await VaultHttpResponse.SendAsync(http, request, maxResponseBytes, ct)
                .ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                session = null;
                retryAt = default;
            }
        }
        catch (HttpRequestException) { }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await shutdown.CancelAsync().ConfigureAwait(false);
        await renewalLoop.ConfigureAwait(false);
        await gate.WaitAsync().ConfigureAwait(false);
        try { session = null; }
        finally
        {
            gate.Release();
            shutdown.Dispose();
        }
    }

    private async Task MaintainAsync(CancellationToken ct)
    {
        try
        {
            // Initialization is demand-driven. Once authenticated, renew even while requests are idle.
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var now = time.GetUtcNow();
                    if (session is { } active && now < active.ExpiresAt)
                    {
                        if (now >= active.RenewAt)
                            await RefreshAsync(ct).ConfigureAwait(false);
                    }
                    else if (loginStarted && now >= retryAt)
                    {
                        session = null;
                        session = await LoginAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (VaultAuthenticationException)
                {
                    // LoginAsync has already deferred the next attempt.
                }
                finally { gate.Release(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        var current = session!;
        if (!current.Renewable) return;

        try
        {
            var requestedAt = time.GetUtcNow();
            using var response = await SendAsync("auth/token/renew-self", current.Token, null, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                await InvalidateRejectedSessionAsync(current.Token, ct).ConfigureAwait(false);
                if (session is not null)
                    Defer(current);
                return;
            }
            session = await ReadSessionAsync(response, requestedAt, ct).ConfigureAwait(false);
        }
        catch (VaultAuthenticationException) when (session is not null)
        {
            Defer(current);
        }
    }

    private void Defer(Session current) =>
        session = current with { RenewAt = time.GetUtcNow().Add(FailureRetryDelay) };

    private async Task<Session> LoginAsync(CancellationToken ct)
    {
        if (time.GetUtcNow() < retryAt)
            throw new VaultAuthenticationException("Vault authentication is temporarily unavailable.");

        try
        {
            var authenticated = await AuthenticateAsync(ct).ConfigureAwait(false);
            retryAt = default;
            return authenticated;
        }
        catch (VaultAuthenticationException)
        {
            retryAt = time.GetUtcNow().Add(FailureRetryDelay);
            throw;
        }
    }

    private async Task<Session> AuthenticateAsync(CancellationToken ct)
    {
        string secretId;
        try { secretId = await credentials.GetSecretIdAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            throw new VaultAuthenticationException("AppRole credentials are unavailable.");
        }
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(secretId))
            throw new VaultAuthenticationException("AppRole credentials are unavailable.");

        var requestedAt = time.GetUtcNow();
        using var content = VaultJsonContent.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("role_id", options.RoleId);
            writer.WriteString("secret_id", secretId);
            writer.WriteEndObject();
        });
        using var login = await SendAsync($"auth/{options.Mount}/login", null, content, ct).ConfigureAwait(false);
        return await ReadSessionAsync(login, requestedAt, ct).ConfigureAwait(false);
    }

    private async Task<Session> ReadSessionAsync(HttpResponseMessage response, DateTimeOffset requestedAt, CancellationToken ct)
    {
        using var json = await ReadSuccessAsync(response, ct).ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("auth", out var auth) || auth.ValueKind != JsonValueKind.Object
            || !auth.TryGetProperty("client_token", out var token) || token.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(token.GetString()) || token.GetString()!.Any(char.IsControl)
            || !auth.TryGetProperty("lease_duration", out var ttl) || ttl.ValueKind != JsonValueKind.Number
            || !ttl.TryGetInt32(out var seconds) || seconds <= 0)
            throw new VaultAuthenticationException("Vault returned an invalid service token.");
        var renewable = auth.TryGetProperty("renewable", out var renew) && renew.ValueKind == JsonValueKind.True;
        var expires = requestedAt.AddSeconds(seconds);
        if (expires <= time.GetUtcNow())
            throw new VaultAuthenticationException("Vault returned an expired lease.");
        return new(token.GetString()!, expires,
            requestedAt.AddSeconds(renewable ? seconds * 0.6 : seconds), renewable);
    }

    private async Task<HttpResponseMessage> SendAsync(string path, string? token, HttpContent? content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "v1/" + path))
        {
            Content = content ?? new StringContent("{}", Encoding.UTF8, "application/json")
        };
        if (token is not null)
            request.Headers.Add("X-Vault-Token", token);
        try { return await VaultHttpResponse.SendAsync(http, request, maxResponseBytes, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new VaultAuthenticationException("Vault authentication timed out.");
        }
        catch (HttpRequestException)
        {
            throw new VaultAuthenticationException("Vault authentication is unavailable.");
        }
    }

    private static async Task<JsonDocument> ReadSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
            throw new VaultAuthenticationException($"Vault authentication returned HTTP {(int)response.StatusCode}.");
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            if (json.RootElement.ValueKind == JsonValueKind.Object)
                return json;
            json.Dispose();
            throw new VaultAuthenticationException("Vault returned an invalid authentication response.");
        }
        catch (JsonException) { throw new VaultAuthenticationException("Vault returned an invalid authentication response."); }
        catch (IOException) { throw new VaultAuthenticationException("Vault authentication response is unavailable."); }
    }

    private static bool IsSegment(string? value) => value is { Length: > 0 and <= 100 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}
