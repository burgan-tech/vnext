using System;
using System.Collections.Generic;
using BBT.Aether;
using BBT.Aether.DistributedCache;
using BBT.Aether.DistributedCache.Dapr;
using BBT.Aether.DistributedCache.Redis;
using BBT.Aether.DistributedLock;
using BBT.Aether.DistributedLock.Dapr;
using BBT.Aether.DistributedLock.Redis;
using BBT.Workflow.Infrastructure.Execution.ResourceLock;
using Dapr.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using StackExchange.Redis;
using Xunit;

namespace BBT.Workflow.Execution.Locks;

/// <summary>
/// Pins the provider switch for the platform's own cache and lock: native Redis is the default, <c>dapr</c>
/// is the deprecated opt-out, the resource lock follows the system lock provider unless it names its own,
/// and a typo or a missing Redis endpoint fails fast instead of failing on the first cache read.
/// </summary>
public sealed class NativeRedisProviderRegistrationTests
{
    [Fact]
    public void Unset_providers_default_to_native_redis_for_cache_lock_and_resource_lock()
    {
        using var provider = Build(new Dictionary<string, string?>());

        provider.GetRequiredService<IDistributedCacheService>().ShouldBeOfType<RedisDistributedCacheService>();
        provider.GetRequiredService<IDistributedLockService>().ShouldBeOfType<RedisDistributedLockService>();
        ResolveResourceLock(provider).ShouldBeOfType<RedisResourceLockService>();
        BBT.Workflow.Caching.CacheActivityHelper.SystemStore.ShouldBe("redis");
    }

    [Fact]
    public void Dapr_opt_out_keeps_the_dapr_cache_lock_and_resource_lock_without_any_redis_connection()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["DistributedCache:Provider"] = "Dapr",
            ["DistributedLock:Provider"] = "dapr",
        }, registerMultiplexer: false);

        provider.GetRequiredService<IDistributedCacheService>().ShouldBeOfType<DaprDistributedCacheService>();
        provider.GetRequiredService<IDistributedLockService>().ShouldBeOfType<DaprDistributedLockService>();
        ResolveResourceLock(provider).ShouldBeOfType<DaprResourceLockService>();
        provider.GetService<IConnectionMultiplexer>().ShouldBeNull();
        BBT.Workflow.Caching.CacheActivityHelper.SystemStore.ShouldBe("dapr");
    }

    [Fact]
    public void Redis_providers_register_the_native_cache_lock_and_resource_lock()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["DistributedCache:Provider"] = "Redis",
            ["DistributedLock:Provider"] = "redis",
        });

        provider.GetRequiredService<IDistributedCacheService>().ShouldBeOfType<RedisDistributedCacheService>();
        provider.GetRequiredService<IDistributedLockService>().ShouldBeOfType<RedisDistributedLockService>();
        ResolveResourceLock(provider).ShouldBeOfType<RedisResourceLockService>();
    }

    [Fact]
    public void Cache_and_lock_switch_independently()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["DistributedLock:Provider"] = "dapr",
        });

        provider.GetRequiredService<IDistributedCacheService>().ShouldBeOfType<RedisDistributedCacheService>();
        provider.GetRequiredService<IDistributedLockService>().ShouldBeOfType<DaprDistributedLockService>();
        ResolveResourceLock(provider).ShouldBeOfType<DaprResourceLockService>();
    }

    [Fact]
    public void Explicit_resource_lock_provider_wins_over_the_system_lock_provider()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["DistributedLock:Provider"] = "redis",
            ["ResourceLock:Provider"] = "dapr",
        });

        provider.GetRequiredService<IDistributedLockService>().ShouldBeOfType<RedisDistributedLockService>();
        ResolveResourceLock(provider).ShouldBeOfType<DaprResourceLockService>();
    }

    [Fact]
    public void Resource_lock_can_opt_into_redis_alone()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["DistributedLock:Provider"] = "dapr",
            ["ResourceLock:Provider"] = "redis",
        });

        provider.GetRequiredService<IDistributedLockService>().ShouldBeOfType<DaprDistributedLockService>();
        ResolveResourceLock(provider).ShouldBeOfType<RedisResourceLockService>();
    }

    [Theory]
    [InlineData("DistributedCache:Provider")]
    [InlineData("DistributedLock:Provider")]
    public void Unknown_provider_fails_fast(string key)
    {
        var ex = Should.Throw<InvalidOperationException>(() => Build(new Dictionary<string, string?>
        {
            [key] = "rediss",
        }));

        ex.Message.ShouldContain(key);
    }

    [Theory]
    [InlineData(null)]                    // no Redis section at all
    [InlineData("Standalone")]            // the shipped appsettings: a mode but no endpoint
    [InlineData("Sentinel")]
    public void Default_redis_without_an_endpoint_fails_fast(string? mode)
    {
        var settings = new Dictionary<string, string?>();
        if (mode is not null)
        {
            settings["Redis:Mode"] = mode;
        }

        var ex = Should.Throw<InvalidOperationException>(() => Build(settings, registerMultiplexer: false, endpoint: false));

        ex.Message.ShouldContain("No Redis endpoint is configured");
    }

    private static IResourceLockService ResolveResourceLock(ServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IResourceLockService>();
    }

    private static ServiceProvider Build(
        Dictionary<string, string?> settings, bool registerMultiplexer = true, bool endpoint = true)
    {
        if (endpoint)
        {
            settings["Redis:Standalone:EndPoints:0"] = "localhost:6379";
        }

        settings["DAPR_STATE_STORE_NAME"] = "state-store";
        settings["DAPR_LOCK_STORE_NAME"] = "lock-store";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddSingleton(Substitute.For<DaprClient>());
        services.AddSingleton(Substitute.For<IApplicationInfoAccessor>());
        if (registerMultiplexer)
        {
            // Stands in for the connection the 'Redis' section would open; registration must reuse it.
            services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        }

        services.AddDistributedCache(configuration);
        services.AddDistributedLock(configuration);
        return services.BuildServiceProvider();
    }
}
