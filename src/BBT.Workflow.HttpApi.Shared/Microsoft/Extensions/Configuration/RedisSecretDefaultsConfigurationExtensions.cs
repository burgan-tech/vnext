namespace Microsoft.Extensions.Configuration;

/// <summary>
/// Lets the native Redis connection read its passwords from the secret the Dapr Redis components
/// already use.
/// <para>
/// Every vNext deployment keeps the Redis passwords in its secret store (the Vault
/// <c>workflow-secret</c>) under the keys the Dapr state, lock and pub/sub components reference:
/// <c>redis-password</c> for the data nodes and <c>sentinel-password</c> for the Sentinels. When the host
/// loads that secret store into configuration (<c>Vault:Enabled</c>), those keys arrive verbatim — not as
/// the <c>Redis:Password</c> / <c>Redis:Sentinel:Password</c> the Aether connection reads. This maps them,
/// so the native connection uses the same credentials as the Dapr components without anyone copying a
/// password into a second secret key.
/// </para>
/// <para>
/// An explicit <c>Redis:Password</c> / <c>Redis:Sentinel:Password</c> (environment, appsettings, a
/// <c>Redis:Password</c> key in the secret) always wins; the mapping only fills an empty value.
/// </para>
/// </summary>
public static class RedisSecretDefaultsConfigurationExtensions
{
    /// <summary>Secret key of the data nodes' password, as the Dapr Redis components reference it.</summary>
    public const string RedisPasswordSecretKey = "redis-password";

    /// <summary>Secret key of the Sentinels' own password, as the Dapr Redis components reference it.</summary>
    public const string SentinelPasswordSecretKey = "sentinel-password";

    /// <summary>
    /// Fills <c>Redis:Password</c> from <c>redis-password</c> and <c>Redis:Sentinel:Password</c> from
    /// <c>sentinel-password</c> when the former is empty. Call after every source that may supply them
    /// (secret store included).
    /// </summary>
    /// <param name="configuration">The host's configuration manager.</param>
    public static IConfigurationManager ApplyRedisSecretDefaults(this IConfigurationManager configuration)
    {
        var overrides = new Dictionary<string, string?>();
        Fill("Redis:Password", RedisPasswordSecretKey);
        Fill("Redis:Sentinel:Password", SentinelPasswordSecretKey);

        if (overrides.Count > 0)
        {
            configuration.AddInMemoryCollection(overrides);
        }

        return configuration;

        void Fill(string target, string secretKey)
        {
            if (!string.IsNullOrEmpty(configuration[target]))
            {
                return;
            }

            var secret = configuration[secretKey];
            if (!string.IsNullOrEmpty(secret))
            {
                overrides[target] = secret;
            }
        }
    }
}
