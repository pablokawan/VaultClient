namespace VaultClient;

internal static class VaultEndpoint
{
    public static void Validate(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        Validate(httpClient.BaseAddress, nameof(httpClient));
    }

    public static void Validate(Uri? address, string parameterName)
    {
        if (address is not { IsAbsoluteUri: true }
            || address.UserInfo.Length != 0 || address.Query.Length != 0
            || address.Fragment.Length != 0 || address.AbsolutePath != "/"
            || (address.Scheme != Uri.UriSchemeHttps
                && !(address.Scheme == Uri.UriSchemeHttp && address.IsLoopback)))
            throw new ArgumentException("An HTTPS Vault server root address is required (loopback HTTP is permitted).",
                parameterName);
    }
}
