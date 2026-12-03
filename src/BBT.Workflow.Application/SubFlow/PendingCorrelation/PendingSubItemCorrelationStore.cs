using BBT.Aether.DistributedCache;
using Microsoft.Extensions.Options;

namespace BBT.Workflow.SubFlow.PendingCorrelation;

/// <inheritdoc cref="IPendingSubItemCorrelationStore" />
/// <remarks>
/// Over the platform's system cache (<see cref="IDistributedCacheService"/>, Redis in a deployment). The key holds the
/// two instance ids only — both are unique, so no domain is needed, and a co-hosted domain reads the same key. One
/// <c>SET</c> with an absolute expiry per SubProcess start; one <c>GET</c> only on a delivery that found no
/// correlation row.
/// </remarks>
public sealed class PendingSubItemCorrelationStore(
    IDistributedCacheService cache,
    IOptions<SubProcessOptions> options,
    TimeProvider timeProvider) : IPendingSubItemCorrelationStore
{
    /// <inheritdoc />
    public Task RecordAsync(PendingSubItemCorrelation pending, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pending);

        return cache.SetAsync(
            KeyOf(pending.ParentInstanceId, pending.SubInstanceId),
            pending,
            DistributedCacheEntryOptions.WithAbsoluteExpiration(
                timeProvider.GetUtcNow().AddSeconds(options.Value.PendingCorrelationTtlSeconds)),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> IsPendingAsync(
        Guid parentInstanceId,
        Guid subInstanceId,
        CancellationToken cancellationToken = default)
        => await cache.GetAsync<PendingSubItemCorrelation>(KeyOf(parentInstanceId, subInstanceId), cancellationToken)
            is not null;

    internal static string KeyOf(Guid parentInstanceId, Guid subInstanceId)
        => $"vnext:sub-pending:{parentInstanceId:N}:{subInstanceId:N}";
}
