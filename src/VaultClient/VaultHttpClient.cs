namespace Vault;

/// <summary>Creates a general-purpose HTTP client for Vault using standard TLS validation.</summary>
public static class VaultHttpClient
{
    public const int DefaultMaxResponseBytes = 16 * 1024 * 1024;

    public static HttpClient Create(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        VaultEndpoint.Validate(address, nameof(address));
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        return new HttpClient(handler) { BaseAddress = address };
    }
}
