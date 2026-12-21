namespace Vault;

/// <summary>Settings for a Vault client and its authentication.</summary>
public sealed class VaultClientSettings
{
    public VaultClientSettings(string address, IVaultTokenSource tokenSource)
        : this(new Uri(address, UriKind.Absolute), tokenSource) { }

    public VaultClientSettings(Uri address, IVaultTokenSource tokenSource)
    {
        VaultEndpoint.Validate(address, nameof(address));
        ArgumentNullException.ThrowIfNull(tokenSource);
        Address = address;
        TokenSource = tokenSource;
    }

    public VaultClientSettings(string address, AppRoleAuthentication authentication)
        : this(new Uri(address, UriKind.Absolute), authentication) { }

    public VaultClientSettings(Uri address, AppRoleAuthentication authentication)
    {
        VaultEndpoint.Validate(address, nameof(address));
        ArgumentNullException.ThrowIfNull(authentication);
        Address = address;
        AppRole = authentication;
    }

    public Uri Address { get; }
    public IVaultTokenSource? TokenSource { get; }
    public AppRoleAuthentication? AppRole { get; }
    public string Mount { get; init; } = "kv";
    public int MaxResponseBytes { get; init; } = VaultHttpClient.DefaultMaxResponseBytes;

    /// <summary>Optional caller-owned transport configured for the same Vault address.</summary>
    public HttpClient? HttpClient { get; init; }

    /// <summary>HTTP timeout for the default transport. A supplied HttpClient controls its own timeout.</summary>
    public TimeSpan? Timeout { get; init; }
}
