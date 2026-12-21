using System.Net;
using System.Text;
using System.Text.Json;
using Vault;

namespace Vault.Testing;

internal static class ClientScenario
{
    public static async Task RunAsync()
    {
        var address = new Uri("https://vault.example.test/");
        using var handler = new FixtureHandler(address);
        using var http = new HttpClient(handler) { BaseAddress = address };
        var tokenSource = new FixtureTokens();
        var settings = new VaultClientSettings(address, tokenSource) { HttpClient = http, Mount = "sample" };
        IVaultClient tokenClient = new VaultClient(settings);
        http.BaseAddress = new Uri("https://unrelated.example.test/");
        Ensure(await tokenClient.ReadAsync("settings") is { Version: 1 }, "facade KV read uses original address and mount");
        Ensure(await tokenClient.CheckHealthAsync() && tokenClient.GetStatus() is null,
            "token authentication provides health without a managed lease");
        using var value = JsonDocument.Parse("""{"value":"fixture"}""");
        Ensure(await tokenClient.WriteAsync("settings", value.RootElement, expectedVersion: 1) == 2,
            "facade preserves versioned KV writes");
        Ensure(await tokenClient.ReadVersionAsync("settings") == 2 && (await tokenClient.ListAsync("settings")).Count == 1,
            "facade preserves KV metadata and list operations");
        await tokenClient.DeleteAsync("settings");
        Ensure(handler.Deletes == 1, "facade preserves KV delete operations");
        await tokenClient.DisposeAsync();
        await tokenClient.DisposeAsync();
        try
        {
            await tokenClient.ReadAsync("settings");
            throw new Exception("Disposed client accepted an operation.");
        }
        catch (ObjectDisposedException) { }
        Ensure(!tokenSource.Disposed && await http.GetAsync(new Uri(address, "v1/auth/token/lookup-self")) is { IsSuccessStatusCode: true },
            "disposing the facade leaves caller-owned transport and authentication untouched");

        try
        {
            await using var mismatch = new VaultClient(settings);
            throw new Exception("Expected address mismatch rejection.");
        }
        catch (ArgumentException) { }

        using var appRoleHandler = new FixtureHandler(address);
        using var appRoleHttp = new HttpClient(appRoleHandler) { BaseAddress = address };
        var credentials = new FixtureCredentials();
        var appRoleSettings = new VaultClientSettings(address.ToString(), new AppRoleAuthentication("fixture-role", credentials))
        {
            HttpClient = appRoleHttp,
            Mount = "sample"
        };
        IVaultClient appRoleClient = new VaultClient(appRoleSettings);
        Ensure(appRoleClient.GetStatus() is { Authenticated: false }, "AppRole facade authenticates on demand");
        await appRoleClient.ReadAsync("settings");
        Ensure(await appRoleClient.CheckHealthAsync() && appRoleClient.GetStatus() is { Authenticated: true, Renewable: true }
            && credentials.Requests == 1 && appRoleHandler.Logins == 1, "AppRole facade shares one managed authentication session");
        await appRoleClient.DisposeAsync();
        Ensure(await appRoleHttp.GetAsync(new Uri(address, "v1/auth/token/lookup-self")) is { IsSuccessStatusCode: true },
            "disposing managed authentication leaves caller-owned transport usable");

        await using var limited = new VaultClient(new VaultClientSettings(address, tokenSource)
        {
            HttpClient = appRoleHttp,
            Mount = "sample",
            MaxResponseBytes = 8
        });
        try
        {
            await limited.ReadAsync("settings");
            throw new Exception("Expected configured response limit rejection.");
        }
        catch (HttpRequestException ex) when (ex.Message.Contains("size limit", StringComparison.Ordinal)) { }
        Console.WriteLine("OK: facade settings enforce the configured response limit");

        await using var defaultClient = new VaultClient(new VaultClientSettings(address, tokenSource)
        {
            Timeout = TimeSpan.FromSeconds(10)
        });
        Ensure(defaultClient.GetStatus() is null, "facade creates and owns its default transport");
    }

    private static void Ensure(bool value, string message)
    {
        if (!value) throw new Exception(message);
        Console.WriteLine("OK: " + message);
    }

    private sealed class FixtureTokens : IVaultTokenSource, IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask<string> GetTokenAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult("fixture-token");

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FixtureCredentials : IAppRoleSecretIdSource
    {
        public int Requests { get; private set; }

        public ValueTask<string> GetSecretIdAsync(CancellationToken cancellationToken)
        {
            Requests++;
            return ValueTask.FromResult("fixture-secret-id");
        }
    }

    private sealed class FixtureHandler(Uri address) : HttpMessageHandler
    {
        public int Logins { get; private set; }
        public int Deletes { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.GetLeftPart(UriPartial.Authority) != address.GetLeftPart(UriPartial.Authority))
                throw new InvalidOperationException("Unexpected request origin.");
            string body = request.RequestUri.AbsolutePath switch
            {
                "/v1/auth/approle/login" => Login(),
                "/v1/auth/token/lookup-self" => "{}",
                "/v1/sample/data/settings" when request.Method == HttpMethod.Post => """{"data":{"version":2}}""",
                "/v1/sample/data/settings" when request.Method == HttpMethod.Delete => Delete(),
                "/v1/sample/data/settings" => """{"data":{"data":{"value":"fixture"},"metadata":{"version":1}}}""",
                "/v1/sample/metadata/settings" when request.RequestUri.Query == "?list=true" => """{"data":{"keys":["fixture"]}}""",
                "/v1/sample/metadata/settings" => """{"data":{"current_version":2}}""",
                _ => throw new InvalidOperationException("Unexpected request path.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }

        private string Login()
        {
            Logins++;
            return """{"auth":{"client_token":"fixture-token","lease_duration":600,"renewable":true}}""";
        }

        private string Delete()
        {
            Deletes++;
            return "{}";
        }
    }
}
