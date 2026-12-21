using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VaultClient;

namespace VaultClient.Testing;

internal static class ManagedCompatibilityScenario
{
    public static async Task RunAsync()
    {
        using var handler = new WriteFixture();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new VaultKvClient(http, new VaultTokenSource("fixture"));
        var values = new { MixedCase = "example", Nested = new { Count = 2 } };

        if (await client.WriteAsync("sample/secret", values, null) != 1)
            throw new InvalidOperationException("Unexpected first version.");
        if (await client.WriteAsync("sample/secret", values, 1, default) != 2)
            throw new InvalidOperationException("Unexpected second version.");
        Console.WriteLine("OK: existing managed object write preserves names and optional CAS");
    }

    private sealed class WriteFixture : HttpMessageHandler
    {
        private int requests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var payload = body.RootElement;
            var values = payload.GetProperty("data");
            if (values.GetProperty("MixedCase").GetString() != "example"
                || values.GetProperty("Nested").GetProperty("Count").GetInt32() != 2)
                throw new InvalidOperationException("Unexpected serialized values.");
            var hasOptions = payload.TryGetProperty("options", out var options);
            if (requests == 0 ? hasOptions : !hasOptions || options.GetProperty("cas").GetInt32() != requests)
                throw new InvalidOperationException("Unexpected CAS options.");
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { data = new { version = requests } })
            };
        }
    }
}
