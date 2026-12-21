using System.Net;
using System.Net.Sockets;
using System.Text;
using VaultClient;

namespace VaultClient.Testing;

internal static class AuthenticationScenario
{
    public static async Task RunAsync()
    {
        var credentials = new FailingCredentialSource();
        var options = new AppRoleOptions("fixture-role");
        using var insecure = new HttpClient { BaseAddress = new Uri("http://example.test/") };
        ExpectInvalidArgument(() => new VaultKvClient(insecure, new VaultTokenSource("fixture")));
        ExpectInvalidArgument(() => new AppRoleTokenSource(insecure, options, credentials));
        ExpectInvalidArgument(() => VaultHttpClient.Create(insecure.BaseAddress!));
        Console.WriteLine("OK: insecure remote endpoints rejected by both clients and the default transport");
        await CheckDefaultTransportAsync();
        await CheckCredentialSourcesAsync();

        using var http = new HttpClient(new NoRequestHandler()) { BaseAddress = new Uri("https://example.test/") };
        await using var auth = new AppRoleTokenSource(http, options, credentials);
        try
        {
            await auth.GetTokenAsync();
            throw new InvalidOperationException("Unavailable credential accepted.");
        }
        catch (VaultAuthenticationException ex)
        {
            if (ex.ToString().Contains(FailingCredentialSource.Diagnostic, StringComparison.Ordinal))
                throw new InvalidOperationException("Credential provider error exposed application diagnostics.");
        }
        if (auth.GetStatus().Authenticated)
            throw new InvalidOperationException("Authentication reported despite missing credential.");
        Console.WriteLine("OK: provider failure is sanitized and leaves authentication unavailable");
    }

    private static async Task CheckDefaultTransportAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var http = VaultHttpClient.Create(new Uri($"http://127.0.0.1:{port}/"));
        var responseTask = http.GetAsync("redirect", timeout.Token);
        using (var peer = await listener.AcceptTcpClientAsync(timeout.Token))
        {
            await using var stream = peer.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
            var response = Encoding.ASCII.GetBytes("HTTP/1.1 302 Found\r\nLocation: /target\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response, timeout.Token);
        }
        listener.Stop();
        using var result = await responseTask;
        if (result.StatusCode != HttpStatusCode.Found)
            throw new InvalidOperationException("Default transport followed or discarded the redirect.");
        Console.WriteLine("OK: default transport does not follow redirects");
    }

    private static async Task CheckCredentialSourcesAsync()
    {
        ExpectInvalidArgument(() => new AppRoleSecretIdSource(" "));
        ExpectInvalidArgument(() => new AppRoleSecretIdSource(null!));
        ExpectInvalidArgument(() => new DelegateAppRoleSecretIdSource(null!));
        var fixedSource = new AppRoleSecretIdSource("fixture-static");
        int requests = 0;
        using var cancellation = new CancellationTokenSource();
        var callbackSource = new DelegateAppRoleSecretIdSource(token =>
        {
            if (token != cancellation.Token)
                throw new InvalidOperationException("The credential provider received a different cancellation token.");
            return ValueTask.FromResult($"fixture-{++requests}");
        });
        if (await fixedSource.GetSecretIdAsync() != "fixture-static"
            || await fixedSource.GetSecretIdAsync() != "fixture-static"
            || await callbackSource.GetSecretIdAsync(cancellation.Token) != "fixture-1"
            || await callbackSource.GetSecretIdAsync(cancellation.Token) != "fixture-2")
            throw new InvalidOperationException("Credential providers returned unexpected values.");
        cancellation.Cancel();
        await ExpectCancellationAsync(fixedSource, cancellation.Token);
        await ExpectCancellationAsync(callbackSource, cancellation.Token);
        if (requests != 2)
            throw new InvalidOperationException("Callback ran after cancellation.");
        Console.WriteLine("OK: built-in credential sources validate inputs, honor cancellation and return credentials");
    }

    private static async Task ExpectCancellationAsync(IAppRoleSecretIdSource source, CancellationToken ct)
    {
        try
        {
            await source.GetSecretIdAsync(ct);
            throw new InvalidOperationException("Cancelled credential request was accepted.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static void ExpectInvalidArgument(Func<object> create)
    {
        try
        {
            create();
            throw new InvalidOperationException("Invalid argument accepted.");
        }
        catch (ArgumentException) { }
    }

    private sealed class FailingCredentialSource : IAppRoleSecretIdSource
    {
        public const string Diagnostic = "private-fixture-diagnostic";

        public ValueTask<string> GetSecretIdAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException(Diagnostic);
    }

    private sealed class NoRequestHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected network request.");
    }
}
