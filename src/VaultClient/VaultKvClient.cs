using System.Net;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace Vault;

public sealed record VaultKvSecret(JsonElement Values, int Version)
{
    public override string ToString() => $"VaultKvSecret {{ Version = {Version} }}";
}
public sealed record VaultKvMetadata(int CurrentVersion, DateTimeOffset? UpdatedAt);

public sealed class VaultRequestException(string operation, HttpStatusCode statusCode)
    : Exception($"Vault {operation} failed (HTTP {(int)statusCode}).")
{
    public HttpStatusCode StatusCode { get; } = statusCode;
}

public sealed class VaultKvClient : IVaultKvClient
{
    private static readonly Regex Segment = new(@"\A[a-zA-Z0-9_-][a-zA-Z0-9_.-]*\z", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General);
    private readonly HttpClient _client;
    private readonly Uri _address;
    private readonly IVaultTokenSource _tokens;
    private readonly string _mount;
    private readonly int _maxResponseBytes;

    public VaultKvClient(HttpClient httpClient, IVaultTokenSource tokens, string mount = "kv",
        int maxResponseBytes = VaultHttpClient.DefaultMaxResponseBytes)
    {
        _address = VaultEndpoint.GetAddress(httpClient);
        ArgumentNullException.ThrowIfNull(tokens);
        if (tokens is AppRoleTokenSource appRole && appRole.Address != _address)
            throw new ArgumentException("The AppRole source and KV client must use the same Vault origin.", nameof(tokens));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResponseBytes);
        if (!IsValidPath(mount))
            throw new ArgumentException("Invalid Vault mount.", nameof(mount));
        _client = httpClient;
        _tokens = tokens;
        _mount = mount;
        _maxResponseBytes = maxResponseBytes;
    }

    public async Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "metadata", path, null, cancellationToken, list: true);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return [];
        EnsureSuccess(response, "list");
        using var document = await ReadJsonAsync(response, cancellationToken);
        return document.RootElement.GetProperty("data").GetProperty("keys").EnumerateArray()
            .Select(key => key.GetString() ?? throw new InvalidDataException("Invalid Vault key.")).ToArray();
    }

    public async Task<VaultKvSecret?> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "data", path, null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        EnsureSuccess(response, "read");
        using var document = await ReadJsonAsync(response, cancellationToken);
        var data = document.RootElement.GetProperty("data");
        return new(data.GetProperty("data").Clone(), data.GetProperty("metadata").GetProperty("version").GetInt32());
    }

    public async Task<VaultKvMetadata?> ReadMetadataAsync(string path, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "metadata", path, null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        EnsureSuccess(response, "metadata read");
        using var document = await ReadJsonAsync(response, cancellationToken);
        var data = document.RootElement.GetProperty("data");
        DateTimeOffset? updated = data.TryGetProperty("updated_time", out var time)
            && time.TryGetDateTimeOffset(out var parsed) ? parsed : null;
        return new(data.GetProperty("current_version").GetInt32(), updated);
    }

    public async Task<int?> ReadVersionAsync(string path, CancellationToken cancellationToken = default) =>
        (await ReadMetadataAsync(path, cancellationToken))?.CurrentVersion;

    [RequiresDynamicCode("Use the JsonElement or JsonTypeInfo overload when compiling for Native AOT.")]
    [RequiresUnreferencedCode("Use the JsonElement or JsonTypeInfo overload when trimming.")]
    public async Task<int> WriteAsync(string path, object values, int? expectedVersion = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedVersion.GetValueOrDefault(), nameof(expectedVersion));
        return await WriteAsync(path, JsonSerializer.SerializeToElement(values, JsonOptions), expectedVersion, cancellationToken);
    }

    public async Task<int> WriteAsync<T>(string path, T values, int? expectedVersion, JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedVersion.GetValueOrDefault(), nameof(expectedVersion));
        return await WriteAsync(path, JsonSerializer.SerializeToElement(values, jsonTypeInfo), expectedVersion, cancellationToken);
    }

    public async Task<int> WriteAsync(string path, JsonElement values, int? expectedVersion = null,
        CancellationToken cancellationToken = default)
    {
        if (expectedVersion < 0)
            throw new ArgumentOutOfRangeException(nameof(expectedVersion));
        using var content = VaultJsonContent.Create(writer =>
        {
            writer.WriteStartObject();
            if (expectedVersion.HasValue)
            {
                writer.WriteStartObject("options");
                writer.WriteNumber("cas", expectedVersion.Value);
                writer.WriteEndObject();
            }
            writer.WritePropertyName("data");
            values.WriteTo(writer);
            writer.WriteEndObject();
        });
        using var response = await SendAsync(HttpMethod.Post, "data", path, content, cancellationToken);
        EnsureSuccess(response, "write");
        using var document = await ReadJsonAsync(response, cancellationToken);
        return document.RootElement.GetProperty("data").GetProperty("version").GetInt32();
    }

    public async Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Delete, "data", path, null, cancellationToken);
        if (response.StatusCode != HttpStatusCode.NotFound)
            EnsureSuccess(response, "delete");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string section, string path,
        HttpContent? content, CancellationToken cancellationToken, bool list = false)
    {
        if (!IsValidPath(path))
            throw new ArgumentException("Invalid Vault path.", nameof(path));
        var token = await _tokens.GetTokenAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsControl))
            throw new InvalidOperationException("Vault authentication is unavailable.");

        var address = new Uri(_address, $"v1/{_mount}/{section}/{path}" + (list ? "?list=true" : ""));
        using var request = new HttpRequestMessage(method, address);
        request.Headers.Add("X-Vault-Token", token);
        request.Content = content;
        var response = await VaultHttpResponse.SendAsync(_client, request, _maxResponseBytes, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            && _tokens is IVaultTokenRejectionHandler observer)
        {
            try { await observer.ObserveRejectionAsync(token, cancellationToken); }
            catch { response.Dispose(); throw; }
        }
        return response;
    }

    internal Uri Address => _address;

    internal static bool IsValidPath(string? path) => !string.IsNullOrEmpty(path) && path.Length <= 500
        && path.Split('/').All(part => Segment.IsMatch(part) && part is not ("." or ".."));

    private static void EnsureSuccess(HttpResponseMessage response, string operation)
    {
        if (!response.IsSuccessStatusCode)
            throw new VaultRequestException(operation, response.StatusCode);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }
}
