using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.Configuration;

/// <summary>
/// The native Redis connection reads its passwords from the secret keys the Dapr Redis components use
/// (<c>redis-password</c>, <c>sentinel-password</c>), and an explicit <c>Redis:*</c> value always wins.
/// </summary>
public class RedisSecretDefaultsConfigurationExtensionsTests
{
    [Fact]
    public void Secret_store_keys_fill_the_redis_passwords()
    {
        var configuration = Build(new()
        {
            ["redis-password"] = "data-secret",
            ["sentinel-password"] = "sentinel-secret",
        });

        configuration.ApplyRedisSecretDefaults();

        configuration["Redis:Password"].ShouldBe("data-secret");
        configuration["Redis:Sentinel:Password"].ShouldBe("sentinel-secret");
    }

    [Fact]
    public void An_explicit_redis_password_wins_over_the_secret_key()
    {
        var configuration = Build(new()
        {
            ["Redis:Password"] = "explicit",
            ["Redis:Sentinel:Password"] = "explicit-sentinel",
            ["redis-password"] = "data-secret",
            ["sentinel-password"] = "sentinel-secret",
        });

        configuration.ApplyRedisSecretDefaults();

        configuration["Redis:Password"].ShouldBe("explicit");
        configuration["Redis:Sentinel:Password"].ShouldBe("explicit-sentinel");
    }

    [Fact]
    public void Without_secret_keys_nothing_is_added()
    {
        var configuration = Build(new() { ["Redis:Mode"] = "Sentinel" });

        configuration.ApplyRedisSecretDefaults();

        configuration["Redis:Password"].ShouldBeNull();
        configuration["Redis:Sentinel:Password"].ShouldBeNull();
    }

    private static ConfigurationManager Build(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(values);
        return configuration;
    }
}
