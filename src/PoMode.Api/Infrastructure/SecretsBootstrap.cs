using Azure.Extensions.AspNetCore.Configuration.Secrets;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;

namespace PoMode.Api.Infrastructure;

public enum SecretSource
{
    KeyVault,
    EnvironmentVariables,
}

public sealed record SecretSourceInfo(SecretSource Source, bool FellBack);

public static class SecretsBootstrap
{
    /// <summary>Pure tier decision: Key Vault when configured and reachable, else environment variables.</summary>
    public static SecretSourceInfo Decide(string? vaultUri, Func<bool> tryConnectKeyVault)
    {
        if (string.IsNullOrWhiteSpace(vaultUri))
        {
            return new SecretSourceInfo(SecretSource.EnvironmentVariables, FellBack: false);
        }

        return tryConnectKeyVault()
            ? new SecretSourceInfo(SecretSource.KeyVault, FellBack: false)
            : new SecretSourceInfo(SecretSource.EnvironmentVariables, FellBack: true);
    }

    /// <summary>Wires the Key Vault configuration provider. Reads "KeyVault:VaultUri" (env: KEYVAULT__VAULTURI).</summary>
    public static SecretSourceInfo Configure(WebApplicationBuilder builder)
    {
        var vaultUri = builder.Configuration["KeyVault:VaultUri"];
        return Decide(vaultUri, () =>
        {
            try
            {
                builder.Configuration.AddAzureKeyVault(
                    new Uri(vaultUri!),
                    new DefaultAzureCredential(),
                    new PoModeKeyVaultSecretManager());
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        });
    }
}

/// <summary>
/// Loads only enabled <c>PoMode--*</c> secrets from the shared vault while preserving the
/// <c>PoMode:</c> configuration prefix expected by PoMode's option bindings.
/// </summary>
public sealed class PoModeKeyVaultSecretManager : KeyVaultSecretManager
{
    private const string AppPrefix = "PoMode--";

    public override bool Load(SecretProperties secret) =>
        (secret.Enabled ?? true)
        && secret.Name.StartsWith(AppPrefix, StringComparison.OrdinalIgnoreCase);

    public override string GetKey(KeyVaultSecret secret) =>
        secret.Name.Replace("--", ConfigurationPath.KeyDelimiter);
}
