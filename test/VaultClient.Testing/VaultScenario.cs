using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vault;
using Vault.Configuration;
using Microsoft.Extensions.Configuration;

namespace Vault.Testing;

internal static class VaultScenario
{
    public static async Task RunAsync(string[] args)
    {
        if (args.Length != 1 || !Uri.TryCreate(args[0], UriKind.Absolute, out var address) || !address.IsLoopback)
            throw new InvalidOperationException("Use the disposable Vault endpoint on loopback.");
        var root = Environment.GetEnvironmentVariable("VAULT_FIXTURE_ROOT")
            ?? throw new InvalidOperationException("Fixture token not set.");
        using var http = VaultHttpClient.Create(address);
        http.Timeout = TimeSpan.FromSeconds(15);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(70));
        var ct = timeout.Token;
        using var _ = await AdminAsync("sys/mounts/kv", """{"type":"kv","options":{"version":"2"}}""");
        using var __ = await AdminAsync("sys/auth/approle", """{"type":"approle"}""");
        using var ___ = await AdminAsync("sys/policies/acl/client-lab", JsonPayload.Policy("""
            path "kv/metadata/sample/lab" { capabilities = ["list"] }
            path "kv/metadata/sample/lab/*" { capabilities = ["list","read"] }
            path "kv/data/sample/lab" { capabilities = ["create","read","update"] }
            path "kv/data/sample/lab/*" { capabilities = ["create","read","update","delete"] }
            path "auth/token/renew-self" { capabilities = ["update"] }
            path "auth/token/lookup-self" { capabilities = ["read"] }
            """));
        using var ____ = await AdminAsync("auth/approle/role/sample", """
            {"token_policies":["client-lab"],"token_no_default_policy":true,"token_period":"12s","secret_id_ttl":"30s","secret_id_num_uses":1}
            """);
        using var role = await AdminAsync("auth/approle/role/sample/role-id");
        var roleId = role.RootElement.GetProperty("data").GetProperty("role_id").GetString()!;
        var invalid = new FixtureSecretIdSource();
        invalid.Set("invalid-fixture-secret-id");
        await using (var rejected = new AppRoleTokenSource(http, new AppRoleOptions(roleId), invalid))
        {
            try
            {
                await rejected.GetTokenAsync(ct);
                throw new InvalidOperationException("Invalid SecretID accepted.");
            }
            catch (VaultAuthenticationException) { }
            Check(!rejected.GetStatus().Authenticated, "invalid AppRole credential rejected");
        }

        var staticCredential = await CreateSecretIdAsync();
        var settings = new VaultClientSettings(address, new AppRoleAuthentication(roleId,
            new AppRoleSecretIdSource(staticCredential))) { HttpClient = http };
        await using (IVaultClient simpleClient = new VaultClient(settings))
        {
            Check(await simpleClient.CheckHealthAsync(ct) && simpleClient.GetStatus() is { Authenticated: true },
                "VaultClient AppRole login with a built-in static credential provider");
            Check((await simpleClient.ListAsync("sample/lab", ct)).Count == 0,
                "VaultClient performs KV operations with the same AppRole session");
        }

        var source = new FixtureSecretIdSource();
        await SupplySecretIdAsync(source);
        var callback = new DelegateAppRoleSecretIdSource(source.GetSecretIdAsync);
        await using var auth = new AppRoleTokenSource(http, new AppRoleOptions(roleId), callback);
        var tokens = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => auth.GetTokenAsync(ct).AsTask()));
        Check(tokens.Distinct(StringComparer.Ordinal).Count() == 1 && source.SuccessfulReads == 1,
            "single AppRole login through the built-in delegate provider");
        Check(auth.GetStatus().Authenticated && auth.GetStatus().Renewable
            && await auth.CheckHealthAsync(ct), "authenticated health and non-sensitive lease status");

        var kv = new VaultKvClient(http, auth);
        const string path = "sample/lab/provider";
        Check(await kv.WriteAsync(path, JsonPayload.Parse("""{"Token":"fixture-one"}"""), 0, ct) == 1, "KV2 CAS create");
        var item = await kv.ReadAsync(path, ct);
        Check(item?.Version == 1 && item.Values.GetProperty("Token").GetString() == "fixture-one", "KV2 read");
        Check((await kv.ListAsync("sample/lab", ct)).Contains("provider"), "KV2 list");
        try
        {
            await kv.WriteAsync(path, JsonPayload.Parse("""{"Token":"fixture-stale"}"""), 0, ct);
            throw new InvalidOperationException("Stale CAS accepted.");
        }
        catch (VaultRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.BadRequest) { }
        Check(await kv.WriteAsync(path, new FixtureSecret("fixture-two"), 1, TestJsonContext.Default.FixtureSecret, ct) == 2,
            "KV2 rotation with source-generated JSON metadata");
        var updated = await kv.ReadAsync(path, ct);
        Check(updated?.Version == 2 && updated.Values.GetProperty("Token").GetString() == "fixture-two",
            "source-generated write preserves property names and values");
        try
        {
            await kv.ReadAsync("other/lab/provider", ct);
            throw new InvalidOperationException("Foreign namespace allowed.");
        }
        catch (VaultRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden) { }
        Check(auth.GetStatus().Authenticated && await auth.GetTokenAsync(ct) == tokens[0], "policy denial does not invalidate a healthy token");

        await kv.WriteAsync("sample/lab", JsonPayload.Parse("""{"Root":"root-fixture"}"""), 0, ct);
        await kv.WriteAsync("sample/lab/group", JsonPayload.Parse("""{"Nested":{"Enabled":true,"Values":["one","two"]}}"""), 0, ct);
        await kv.WriteAsync("sample/lab/group/leaf", JsonPayload.Parse("""{"Count":7}"""), 0, ct);
        using (var watched = (ConfigurationRoot)new ConfigurationBuilder()
            .AddVaultConfiguration(kv, "sample/lab", reloadInterval: TimeSpan.FromMilliseconds(250)).Build())
        {
            Check(watched["Root"] == "root-fixture"
                && watched["group:Nested:Enabled"]?.Equals("true", StringComparison.OrdinalIgnoreCase) == true
                && watched["group:Nested:Values:1"] == "two"
                && watched["group:leaf:Count"] == "7",
                "configuration provider flattens base, objects, arrays and leaf/folder paths");
            await kv.WriteAsync("sample/lab/group/leaf", JsonPayload.Parse("""{"Count":8}"""), 1, ct);
            await WaitForAsync(() => watched["group:leaf:Count"] == "8", ct);
            Check(watched["group:leaf:Count"] == "8", "optional configuration refresh");
            await kv.DeleteAsync("sample/lab/group/leaf", ct);
            await WaitForAsync(() => watched["group:leaf:Count"] is null, ct);
            Check(watched["group:leaf:Count"] is null, "deleted values no longer appear in configuration");
        }
        using var configuration = (ConfigurationRoot)new ConfigurationBuilder().AddVaultConfiguration(kv, "sample/lab").Build();
        var provider = configuration.Providers.OfType<VaultConfigurationProvider>().Single();

        // Exceed the original lifetime with no application calls. The service token must survive.
        await Task.Delay(TimeSpan.FromSeconds(16), ct);
        Check(await auth.GetTokenAsync(ct) == tokens[0] && (await kv.ReadAsync(path, ct))?.Version == 2,
            "idle renewal preserves the token after its original lease");
        using var revoke = await AdminAsync("auth/token/revoke", JsonPayload.Token(tokens[0]));
        try { await provider.RefreshAsync(ct); throw new InvalidOperationException("Revoked token accepted."); }
        catch (VaultRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden) { }
        catch (VaultAuthenticationException) { }
        Check(configuration["Root"] == "root-fixture", "failed refresh retains previous snapshot");
        Check(!auth.GetStatus().Authenticated, "revoked session is discarded");
        await SupplySecretIdAsync(source);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        var replaced = false;
        while (DateTime.UtcNow < deadline)
        {
            try { replaced = await auth.GetTokenAsync(ct) != tokens[0]; }
            catch (VaultAuthenticationException) { }
            if (replaced) break;
            await Task.Delay(500, ct);
        }
        Check(replaced && (await kv.ReadAsync(path, ct))?.Version == 2, "re-authentication after revocation through the credential provider");
        await kv.DeleteAsync(path, ct);
        Check(await kv.ReadAsync(path, ct) is null, "KV2 soft delete");

        async Task SupplySecretIdAsync(FixtureSecretIdSource source)
        {
            source.Set(await CreateSecretIdAsync());
        }

        async Task<string> CreateSecretIdAsync()
        {
            using var response = await AdminAsync("auth/approle/role/sample/secret-id", "{}");
            return response.RootElement.GetProperty("data").GetProperty("secret_id").GetString()!;
        }

        async Task<JsonDocument> AdminAsync(string path, string? body = null)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, "v1/" + path);
            request.Headers.Add("X-Vault-Token", root);
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode == System.Net.HttpStatusCode.NoContent) return JsonDocument.Parse("{}");
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        }

        static void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            Console.WriteLine("OK: " + label);
        }

        static async Task WaitForAsync(Func<bool> predicate, CancellationToken cancellationToken)
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (!predicate() && DateTime.UtcNow < until)
                await Task.Delay(100, cancellationToken);
        }
    }
}

internal sealed class FixtureSecretIdSource : IAppRoleSecretIdSource
{
    private string? secretId;
    private int successfulReads;
    public int SuccessfulReads => Volatile.Read(ref successfulReads);

    public void Set(string value) => Interlocked.Exchange(ref secretId, value);

    public ValueTask<string> GetSecretIdAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var value = Interlocked.Exchange(ref secretId, null);
        if (value is null)
            throw new VaultAuthenticationException("No fixture credential available.");
        Interlocked.Increment(ref successfulReads);
        return ValueTask.FromResult(value);
    }
}

internal static class JsonPayload
{
    public static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    public static string Policy(string policy) => StringProperty("policy", policy);
    public static string Token(string token) => StringProperty("token", token);

    private static string StringProperty(string propertyName, string value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString(propertyName, value);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}

internal sealed record FixtureSecret(string Token);

[JsonSerializable(typeof(FixtureSecret))]
internal sealed partial class TestJsonContext : JsonSerializerContext;
