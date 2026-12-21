namespace Vault;

/// <summary>Configures AppRole authentication with a SecretID or a caller-provided credential source.</summary>
public sealed class AppRoleAuthentication(string roleId, IAppRoleSecretIdSource credentials, string mount = "approle")
{
    /// <summary>Configures authentication using a reusable SecretID.</summary>
    public AppRoleAuthentication(string roleId, string secretId, string mount = "approle")
        : this(roleId, new AppRoleSecretIdSource(secretId), mount) { }

    public string RoleId { get; } = roleId;
    public IAppRoleSecretIdSource Credentials { get; } = credentials;
    public string Mount { get; } = mount;
}
