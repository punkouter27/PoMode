using Azure.Security.KeyVault.Secrets;
using PoMode.Api.Infrastructure;
using Xunit;

namespace PoMode.Unit.Infrastructure;

public class SecretsBootstrapTests
{
    [Fact]
    public void The_secret_source_follows_the_vault_uri_and_its_reachability()
    {
        // No vault uri means environment variables without fallback flag
        {
            var infoNull = SecretsBootstrap.Decide(null, tryConnectKeyVault: () => throw new InvalidOperationException("must not be called"));
            Assert.Equal(SecretSource.EnvironmentVariables, infoNull.Source);
            Assert.False(infoNull.FellBack);

            var infoBlank = SecretsBootstrap.Decide("   ", tryConnectKeyVault: () => throw new InvalidOperationException("must not be called"));
            Assert.Equal(SecretSource.EnvironmentVariables, infoBlank.Source);
            Assert.False(infoBlank.FellBack);
        }

        // Vault connectivity determines source and fallback flag
        {
            var infoReachable = SecretsBootstrap.Decide("https://poshared-kv.vault.azure.net/", () => true);
            Assert.Equal(SecretSource.KeyVault, infoReachable.Source);
            Assert.False(infoReachable.FellBack);

            var infoUnreachable = SecretsBootstrap.Decide("https://poshared-kv.vault.azure.net/", () => false);
            Assert.Equal(SecretSource.EnvironmentVariables, infoUnreachable.Source);
            Assert.True(infoUnreachable.FellBack);
        }
    }

    [Fact]
    public void Secret_manager_loads_only_enabled_PoMode_secrets_and_preserves_prefix()
    {
        var manager = new PoModeKeyVaultSecretManager();
        var props = new SecretProperties("PoMode--Push--VapidPrivateKey") { Enabled = true };

        Assert.True(manager.Load(props));
        Assert.Equal("PoMode:Push:VapidPrivateKey", manager.GetKey(SecretModelFactory.KeyVaultSecret(props, "secret")));

        Assert.False(manager.Load(new SecretProperties("PoWatch--AzureStorage--ServiceUri") { Enabled = true }));
        Assert.False(manager.Load(new SecretProperties("AzureAI--ApiKey") { Enabled = true }));
        Assert.False(manager.Load(new SecretProperties("PoMode--AcoustId--ClientKey") { Enabled = false }));
    }
}
