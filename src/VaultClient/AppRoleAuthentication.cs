namespace Vault;

/// <summary>Configures AppRole authentication with a caller-provided SecretID source.</summary>
public sealed class AppRoleAuthentication(string roleId, IAppRoleSecretIdSource credentials, string mount = "approle")
{
    public string RoleId { get; } = roleId;
    public IAppRoleSecretIdSource Credentials { get; } = credentials;
    public string Mount { get; } = mount;
}
