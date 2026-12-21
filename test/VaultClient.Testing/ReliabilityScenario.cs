using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace VaultClient.Testing;

internal static class ReliabilityScenario
{
    public static async Task RunAsync()
    {
        await CheckAuthenticationRetryAsync();
        await CheckResponseTimeoutAsync();
        using var document = JsonDocument.Parse("""{"Value":"fixture-sensitive"}""");
        var secret = new VaultKvSecret(document.RootElement, 2);
        var options = new AppRoleOptions("fixture-sensitive");
        if (secret.ToString().Contains("fixture-sensitive", StringComparison.Ordinal)
            || options.ToString().Contains("fixture-sensitive", StringComparison.Ordinal))
            throw new InvalidOperationException("Sensitive data appeared in record formatting.");
        Console.WriteLine("OK: secret and role records redact credential values");
    }

    private static async Task CheckAuthenticationRetryAsync()
    {
        var clock = new FixtureClock();
        using var handler = new AuthenticationHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var credentialAvailable = false;
        var requests = 0;
        var source = new DelegateAppRoleSecretIdSource(_ =>
        {
            Interlocked.Increment(ref requests);
            if (!credentialAvailable)
                throw new InvalidOperationException("Unavailable fixture credential.");
            return ValueTask.FromResult("fixture");
        });
        await using var auth = new AppRoleTokenSource(http, new AppRoleOptions("fixture"), source, clock);

        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => ExpectAuthenticationFailureAsync(auth)));
        if (requests != 1 || auth.GetStatus().Authenticated)
            throw new InvalidOperationException("Concurrent failed logins were not limited.");
        credentialAvailable = true;
        clock.Advance(TimeSpan.FromSeconds(6));
        if (await auth.GetTokenAsync() != "fixture-token-1" || requests != 2)
            throw new InvalidOperationException("Authentication did not recover after cooldown.");
        Console.WriteLine("OK: concurrent login failures share a cooldown and recover");

        clock.Advance(TimeSpan.FromSeconds(8));
        if (await auth.GetTokenAsync() != "fixture-token-1"
            || handler.Renewals != 1 || handler.Lookups != 1 || requests != 2)
            throw new InvalidOperationException("Renewal denial invalidated an active token.");
        Console.WriteLine("OK: renewal permission denial preserves a valid session");

        handler.Revoked = true;
        clock.Advance(TimeSpan.FromSeconds(3)); // Renewal retry has not elapsed.
        await auth.ObserveRejectionAsync("fixture-token-1", CancellationToken.None);
        if (auth.GetStatus().Authenticated
            || await auth.GetTokenAsync() != "fixture-token-2" || requests != 3)
            throw new InvalidOperationException("Confirmed invalid session was not replaced.");
        Console.WriteLine("OK: confirmed revocation permits immediate re-authentication");
    }

    private static async Task ExpectAuthenticationFailureAsync(AppRoleTokenSource auth)
    {
        try
        {
            await auth.GetTokenAsync();
            throw new InvalidOperationException("Unexpected authentication success.");
        }
        catch (VaultAuthenticationException) { }
    }

    private static async Task CheckResponseTimeoutAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var http = VaultHttpClient.Create(new Uri($"http://127.0.0.1:{port}/"));
        http.Timeout = TimeSpan.FromMilliseconds(500);
        var client = new VaultKvClient(http, new VaultTokenSource("fixture"));
        var read = client.ReadAsync("sample/settings");
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        await using var stream = peer.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Length: 100\r\nContent-Type: application/json\r\n\r\n{"), timeout.Token);
        try
        {
            await read.WaitAsync(timeout.Token);
            throw new InvalidOperationException("Incomplete response was accepted.");
        }
        catch (OperationCanceledException) when (!timeout.IsCancellationRequested) { }
        Console.WriteLine("OK: default HTTP timeout includes response download");
    }

    private sealed class FixtureClock : TimeProvider
    {
        private long ticks = DateTimeOffset.UtcNow.Ticks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);

        public void Advance(TimeSpan duration) => Interlocked.Add(ref ticks, duration.Ticks);

        // Foreground retries are driven by this clock; the real lab covers idle timer renewal.
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => new IdleTimer();

        private sealed class IdleTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class AuthenticationHandler : HttpMessageHandler
    {
        private int logins;
        public int Renewals;
        public int Lookups;
        public bool Revoked;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            HttpResponseMessage response;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/v1/auth/approle/login":
                    logins++;
                    response = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$$"""{"auth":{"client_token":"fixture-token-{{{logins}}}","lease_duration":12,"renewable":true}}""",
                            Encoding.UTF8, "application/json")
                    };
                    break;
                case "/v1/auth/token/renew-self":
                    Renewals++;
                    response = new HttpResponseMessage(HttpStatusCode.Forbidden);
                    break;
                case "/v1/auth/token/lookup-self":
                    Lookups++;
                    response = new HttpResponseMessage(Revoked ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
                    break;
                default:
                    throw new InvalidOperationException("Unexpected request.");
            }
            return Task.FromResult(response);
        }
    }
}
