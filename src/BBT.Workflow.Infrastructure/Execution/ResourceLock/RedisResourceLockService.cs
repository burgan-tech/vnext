using BBT.Workflow.Execution;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace BBT.Workflow.Infrastructure.Execution.ResourceLock;

/// <summary>
/// Native Redis implementation of <see cref="IResourceLockService"/>: talks to Redis directly through the
/// shared <see cref="IConnectionMultiplexer"/> instead of the Dapr lock building block.
///
/// <para>
/// Selected when <c>ResourceLock:Provider</c> is <c>redis</c>, or when it is unset and the system lock
/// provider (<c>DistributedLock:Provider</c>) is <c>redis</c>. Every operation is one Lua script, so the
/// owner check and the write are atomic. Semantics match <see cref="NpgsqlResourceLockService"/>, not the
/// Dapr store: the owner may re-acquire (refreshing the TTL), and <see cref="ExtendAsync"/> is a real
/// extension guarded on <c>owner AND not expired</c> — an expired key is gone in Redis, so a lapsed
/// lease is never resurrected.
/// </para>
///
/// <para>
/// Keys are namespaced with <see cref="KeyPrefix"/>, the same namespace the Postgres store uses, so a
/// domain-authored resource key cannot collide with a platform key in the same Redis.
/// </para>
/// </summary>
public sealed class RedisResourceLockService(
    IConnectionMultiplexer connection,
    ILogger<RedisResourceLockService> logger) : IResourceLockService
{
    /// <summary>Namespace for workflow resource locks.</summary>
    internal const string KeyPrefix = "wfres:";

    // Free, or already ours → (re)take it with the new TTL.
    private const string AcquireScript = """
        local current = redis.call('GET', KEYS[1])
        if (not current) or current == ARGV[1] then
            redis.call('SET', KEYS[1], ARGV[1], 'PX', ARGV[2])
            return 1
        end
        return 0
        """;

    // 1 = released by us, 0 = nothing to release, -1 = held by someone else.
    private const string ReleaseScript = """
        local current = redis.call('GET', KEYS[1])
        if not current then
            return 0
        end
        if current == ARGV[1] then
            redis.call('DEL', KEYS[1])
            return 1
        end
        return -1
        """;

    private const string ExtendScript = """
        if redis.call('GET', KEYS[1]) == ARGV[1] then
            return redis.call('PEXPIRE', KEYS[1], ARGV[2])
        end
        return 0
        """;

    /// <inheritdoc />
    public async Task<bool> AcquireAsync(
        string resourceKey, string owner, int ttlSeconds, CancellationToken cancellationToken)
    {
        var result = (long)await connection.GetDatabase().ScriptEvaluateAsync(
            AcquireScript,
            [(RedisKey)Prefixed(resourceKey)],
            [owner, ToMilliseconds(ttlSeconds)]);

        if (result == 1)
        {
            logger.ResourceLockAcquired(resourceKey, owner, ttlSeconds);
            return true;
        }

        logger.ResourceLockAcquireConflict(resourceKey, owner);
        return false;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Idempotent like the other stores: a missing key (TTL lapsed, never held) satisfies "this owner no
    /// longer holds the lock" and returns <c>true</c>; only a key held by another owner returns
    /// <c>false</c>.
    /// </remarks>
    public async Task<bool> ReleaseAsync(string resourceKey, string owner, CancellationToken cancellationToken)
    {
        var result = (long)await connection.GetDatabase().ScriptEvaluateAsync(
            ReleaseScript,
            [(RedisKey)Prefixed(resourceKey)],
            [owner]);

        switch (result)
        {
            case 1:
                logger.ResourceLockReleased(resourceKey, owner);
                return true;
            case 0:
                logger.ResourceLockReleaseNoop(resourceKey, owner);
                return true;
            default:
                logger.ResourceLockReleaseFailed(resourceKey, owner, "LockBelongsToOthers");
                return false;
        }
    }

    /// <inheritdoc />
    public async Task<bool> ExtendAsync(
        string resourceKey, string owner, int ttlSeconds, CancellationToken cancellationToken)
    {
        var result = (long)await connection.GetDatabase().ScriptEvaluateAsync(
            ExtendScript,
            [(RedisKey)Prefixed(resourceKey)],
            [owner, ToMilliseconds(ttlSeconds)]);

        if (result == 1)
        {
            logger.ResourceLockExtended(resourceKey, owner, ttlSeconds);
            return true;
        }

        logger.ResourceLockExtendFailed(resourceKey, owner);
        return false;
    }

    private static string Prefixed(string resourceKey) => KeyPrefix + resourceKey;

    // PX 0 / negative is a Redis error; a non-positive TTL is clamped to the shortest lease instead.
    private static long ToMilliseconds(int ttlSeconds) => Math.Max(1, ttlSeconds) * 1000L;
}
