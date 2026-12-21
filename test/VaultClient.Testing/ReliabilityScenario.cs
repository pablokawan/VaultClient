using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Vault.Testing;

internal static class ReliabilityScenario
{
    public static async Task RunAsync()
    {
        await CheckAuthenticationRetryAsync();
        await CheckResponseTimeoutAsync();
        await CheckResponseLimitAsync();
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
        var vault = new VaultKvClient(http, auth);
        http.BaseAddress = new Uri("https://changed.example.test/");
        try
        {
            _ = new VaultKvClient(http, auth);
            throw new InvalidOperationException("AppRole credentials were accepted for a different origin.");
        }
        catch (ArgumentException ex) when (ex.ParamName == "tokens") { }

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

        handler.Revoked = false;
        if (!await auth.CheckHealthAsync() || await vault.ReadAsync("sample/settings") is not { Version: 1 })
            throw new InvalidOperationException("Expected health and KV results from the original endpoint.");
        Console.WriteLine("OK: login, renewal, lookup, health and KV requests retain the original endpoint");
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

    private static async Task CheckResponseLimitAsync()
    {
        const string json = """{"data":{"data":{"value":"fixture"},"metadata":{"version":1}}}""";
        var payload = Encoding.UTF8.GetBytes(json);
        using var handler = new ResponseHandler(() => new StreamContent(new UnseekableStream(payload)));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        var small = new VaultKvClient(http, new VaultTokenSource("fixture"), maxResponseBytes: payload.Length - 1);
        await ExpectOversizedResponseAsync(small);

        var exact = new VaultKvClient(http, new VaultTokenSource("fixture"), maxResponseBytes: payload.Length);
        if (await exact.ReadAsync("sample/settings") is not { Version: 1 })
            throw new InvalidOperationException("A response at the size limit was rejected.");

        using var declaredLengthHandler = new ResponseHandler(() =>
        {
            var content = new StringContent(json);
            content.Headers.ContentLength = 16 * 1024 * 1024 + 1;
            return content;
        });
        using var declaredLengthHttp = new HttpClient(declaredLengthHandler) { BaseAddress = http.BaseAddress };
        await ExpectOversizedResponseAsync(new VaultKvClient(declaredLengthHttp, new VaultTokenSource("fixture")));

        using var authHandler = new ResponseHandler(() => new StringContent(
            """{"auth":{"client_token":"fixture","lease_duration":60,"renewable":true}}"""));
        using var authHttp = new HttpClient(authHandler) { BaseAddress = http.BaseAddress };
        await using var auth = new AppRoleTokenSource(authHttp, new AppRoleOptions("fixture"),
            new AppRoleSecretIdSource("fixture"), maxResponseBytes: 16);
        await ExpectAuthenticationFailureAsync(auth);

        Console.WriteLine("OK: default and configurable response limits cover declared and streamed body sizes");
    }

    private static async Task ExpectOversizedResponseAsync(VaultKvClient client)
    {
        try
        {
            await client.ReadAsync("sample/settings");
            throw new InvalidOperationException("An oversized response was accepted.");
        }
        catch (HttpRequestException ex) when (ex.Message.Contains("size limit", StringComparison.Ordinal)) { }
    }

    private sealed class UnseekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private sealed class ResponseHandler(Func<HttpContent> content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content() });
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
            if (request.RequestUri!.GetLeftPart(UriPartial.Authority) != "http://localhost")
                throw new InvalidOperationException("A Vault request changed its original endpoint.");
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
                case "/v1/kv/data/sample/settings":
                    response = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"data":{"data":{"value":"fixture"},"metadata":{"version":1}}}""",
                            Encoding.UTF8, "application/json")
                    };
                    break;
                default:
                    throw new InvalidOperationException("Unexpected request.");
            }
            return Task.FromResult(response);
        }
    }
}
