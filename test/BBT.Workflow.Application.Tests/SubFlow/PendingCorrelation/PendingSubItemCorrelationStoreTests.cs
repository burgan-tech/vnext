using System;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.DistributedCache;
using BBT.Workflow.SubFlow.PendingCorrelation;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.SubFlow.PendingCorrelation;

/// <summary>
/// The pending-relation record lives for the configured time only (D5: 210 s by default, no cleanup call): its expiry
/// is what bounds the redelivery of a delivery that outran the parent's commit.
/// </summary>
public sealed class PendingSubItemCorrelationStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
    private readonly IDistributedCacheService _cache = Substitute.For<IDistributedCacheService>();
    private readonly TimeProvider _time = new FixedTime(Now);

    [Fact]
    public void TheDefaultTimeToLiveIs210Seconds()
        => new SubProcessOptions().PendingCorrelationTtlSeconds.ShouldBe(210);

    [Theory]
    [InlineData(210)]
    [InlineData(30)]
    public async Task Record_WritesOneEntryThatExpiresAfterTheConfiguredTime(int ttlSeconds)
    {
        var pending = new PendingSubItemCorrelation { ParentInstanceId = Guid.NewGuid(), SubInstanceId = Guid.NewGuid() };

        await CreateStore(ttlSeconds).RecordAsync(pending);

        await _cache.Received(1).SetAsync(
            PendingSubItemCorrelationStore.KeyOf(pending.ParentInstanceId, pending.SubInstanceId),
            pending,
            Arg.Is<DistributedCacheEntryOptions>(o =>
                o.AbsoluteExpiration == Now.AddSeconds(ttlSeconds) && o.SlidingExpiration == null),
            Arg.Any<CancellationToken>());
        // No cleanup: nothing ever removes the entry, its expiry does.
        await _cache.DidNotReceiveWithAnyArgs().RemoveAsync(default!, default);
    }

    [Fact]
    public async Task IsPending_IsTrueOnlyWhileTheEntryExists()
    {
        var parentId = Guid.NewGuid();
        var subId = Guid.NewGuid();
        var key = PendingSubItemCorrelationStore.KeyOf(parentId, subId);
        _cache.GetAsync<PendingSubItemCorrelation>(key, Arg.Any<CancellationToken>())
            .Returns(new PendingSubItemCorrelation(), (PendingSubItemCorrelation?)null);
        var store = CreateStore(210);

        (await store.IsPendingAsync(parentId, subId)).ShouldBeTrue();
        (await store.IsPendingAsync(parentId, subId)).ShouldBeFalse(); // expired
    }

    [Fact]
    public void TheKeyNamesBothInstancesAndNoDomain()
    {
        var parentId = Guid.NewGuid();
        var subId = Guid.NewGuid();

        PendingSubItemCorrelationStore.KeyOf(parentId, subId)
            .ShouldBe($"vnext:sub-pending:{parentId:N}:{subId:N}");
    }

    private PendingSubItemCorrelationStore CreateStore(int ttlSeconds)
        => new(_cache, Options.Create(new SubProcessOptions { PendingCorrelationTtlSeconds = ttlSeconds }), _time);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
