using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Definitions;
using BBT.Workflow.Gateway;
using BBT.Workflow.Instances;
using BBT.Workflow.SubFlow;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.SubFlow;

/// <summary>
/// The durable backup of the cross-domain sub-fault relay (vnext#1256). The Inbox delivers the fault
/// here when its parent lives in another domain; the outcome decides whether the Inbox stops or
/// delivers the event again. A fault is revocable and this delivery can be minutes late, so only a
/// fault the sub item still rests in is relayed.
/// </summary>
public sealed class CrossDomainFaultBackupServiceTests
{
    private const string ParentDomain = "parent-domain";
    private static readonly Guid ParentId = Guid.NewGuid();

    private readonly IInstanceRepository _repository = Substitute.For<IInstanceRepository>();
    private readonly IInstanceCommandGateway _gateway = Substitute.For<IInstanceCommandGateway>();
    private readonly RecordingLogger _logger = new();

    [Fact]
    public async Task RelayAsync_WhenTheSubItemStillRestsInThatFault_RelaysItOnceWithSyncOff()
    {
        var subItem = FaultedSubItem(ParentId);
        var input = InputFor(subItem, sync: true);
        _gateway.FaultAsync(Arg.Any<SubFlowFaultedInput>(), Arg.Any<CancellationToken>()).Returns(Result.Ok());

        var outcome = await CreateService().RelayAsync(input, CancellationToken.None);

        outcome.ShouldBe(CrossDomainFaultBackupOutcome.Relayed);
        // The sync caller was answered by the relay or gave up long ago: never an inline parent chain here.
        await _gateway.Received(1).FaultAsync(
            Arg.Is<SubFlowFaultedInput>(i =>
                i.InstanceId == ParentId && i.Domain == ParentDomain && i.SubInstanceId == subItem.Id && !i.Sync),
            Arg.Any<CancellationToken>());
        _logger.EventIds.ShouldBe([40146]);
    }

    [Fact]
    public async Task RelayAsync_BoundsTheCrossDomainCall_BelowTheInboxForwardTimeout()
    {
        // The Inbox handles one event at a time: a parent domain that hangs must not hold the delivery
        // for the Inbox's whole 60 s invocation timeout.
        CrossDomainFaultBackupService.RemoteBound.ShouldBeLessThan(TimeSpan.FromSeconds(60));

        var subItem = FaultedSubItem(ParentId);
        CancellationToken seen = default;
        _gateway.FaultAsync(Arg.Any<SubFlowFaultedInput>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                seen = call.ArgAt<CancellationToken>(1);
                return Result.Ok();
            });

        await CreateService().RelayAsync(InputFor(subItem), CancellationToken.None);

        // Not the caller's token (None can never be cancelled): a linked one carrying the bound.
        seen.CanBeCanceled.ShouldBeTrue();
    }

    // The relay gets a head start: the outbox path is fast enough (20–58 ms behind the relay in the
    // lab) that a pause on the relay's path would let this backup settle the parent first.

    [Fact]
    public async Task RelayAsync_HoldsAYoungFault_UntilTheRelayHasHadItsHeadStart_ThenReadsTheSubItem()
    {
        var subItem = FaultedSubItem(ParentId);
        var input = InputFor(subItem);
        _gateway.FaultAsync(Arg.Any<SubFlowFaultedInput>(), Arg.Any<CancellationToken>()).Returns(Result.Ok());
        var steps = new List<string>();
        _repository.When(r => r.FindLeanByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()))
            .Do(_ => steps.Add("read"));
        var service = CreateService(
            now: input.FaultedAt.AddMilliseconds(300),
            delay: (wait, _) =>
            {
                steps.Add($"wait {wait.TotalMilliseconds:0}");
                return Task.CompletedTask;
            });

        var outcome = await service.RelayAsync(input, CancellationToken.None);

        outcome.ShouldBe(CrossDomainFaultBackupOutcome.Relayed);
        // The sub item is read AFTER the wait: a retry that revived it meanwhile must be seen.
        steps.ShouldBe(["wait 1700", "read"]);
    }

    [Fact]
    public async Task RelayAsync_DoesNotHoldARedelivery()
    {
        var subItem = FaultedSubItem(ParentId);
        var input = InputFor(subItem);
        _gateway.FaultAsync(Arg.Any<SubFlowFaultedInput>(), Arg.Any<CancellationToken>()).Returns(Result.Ok());
        var waited = false;
        var service = CreateService(
            now: input.FaultedAt.AddMinutes(1),
            delay: (_, _) =>
            {
                waited = true;
                return Task.CompletedTask;
            });

        await service.RelayAsync(input, CancellationToken.None);

        waited.ShouldBeFalse();
    }

    [Theory]
    [InlineData(0, 2000)]       // just faulted
    [InlineData(1500, 500)]
    [InlineData(2000, 0)]       // exactly the head start
    [InlineData(60000, 0)]      // a redelivery
    [InlineData(-30000, 2000)]  // stamped by a clock ahead of this host's: the head start, never the skew
    public void HeadStartRemaining_IsMeasuredFromTheFault_AndNeverExceedsTheHeadStart(int ageMs, int expectedMs)
    {
        var faultedAt = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);

        CrossDomainFaultBackupService.HeadStartRemaining(faultedAt, faultedAt.AddMilliseconds(ageMs))
            .ShouldBe(TimeSpan.FromMilliseconds(expectedMs));
    }

    [Fact]
    public void TheHeadStartPlusTheRemoteBound_StayUnderTheInboxLease()
    {
        // Inbox LeaseDuration is 30 s and its forward timeout 60 s (workers/…Inbox/appsettings.json).
        (CrossDomainFaultBackupService.RelayHeadStart + CrossDomainFaultBackupService.RemoteBound)
            .ShouldBeLessThan(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task RelayAsync_WhenARetryRevivedTheSubItem_RelaysNothing_AndEndsTheDelivery()
    {
        // The fault was lost, an operator retried the child, and this delivery arrives minutes later:
        // relaying it would fault a parent whose child is alive.
        var subItem = FaultedSubItem(ParentId);
        var input = InputFor(subItem);
        // What the retry leaves in the database: the same sub item, Active, with no CompletedAt
        // (IInstanceRepository.TryUnfaultAsync writes it; the aggregate has no method for it).
        var revived = SubItemOf(ParentId, subItem.Id);
        revived.Active();
        Stub(revived);

        var outcome = await CreateService().RelayAsync(input, CancellationToken.None);

        outcome.ShouldBe(CrossDomainFaultBackupOutcome.Stale);
        await _gateway.DidNotReceiveWithAnyArgs().FaultAsync(default!, default);
        _logger.EventIds.ShouldBe([40144]);
    }

    [Fact]
    public async Task RelayAsync_WhenTheSubItemFaultedAgainSince_RelaysNothing_TheNewerFaultHasItsOwnEvent()
    {
        var subItem = FaultedSubItem(ParentId);
        var olderFault = InputFor(subItem) with { FaultedAt = subItem.CompletedAt!.Value.AddMinutes(-3) };

        var outcome = await CreateService().RelayAsync(olderFault, CancellationToken.None);

        outcome.ShouldBe(CrossDomainFaultBackupOutcome.Stale);
        await _gateway.DidNotReceiveWithAnyArgs().FaultAsync(default!, default);
    }

    [Fact]
    public async Task RelayAsync_WhenTheSubItemIsNotFound_AsksForAnotherDelivery_AndRelaysNothing()
    {
        // The caller supplies the body: a fault that cannot be checked against a sub item hosted
        // here is not relayed on its word. It ends as a dead letter, visible to an operator.
        var input = InputFor(FaultedSubItem(ParentId));
        _repository.FindLeanByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((Instance?)null);

        var outcome = await CreateService(stubSubItem: null).RelayAsync(input, CancellationToken.None);

        outcome.ShouldBe(CrossDomainFaultBackupOutcome.Retry);
        await _gateway.DidNotReceiveWithAnyArgs().FaultAsync(default!, default);
        _logger.Messages.ShouldHaveSingleItem().ShouldContain("sub_item_not_found");
    }

    [Fact]
    public async Task RelayAsync_WhenTheSubItemNamesAnotherParent_AsksForAnotherDelivery_AndRelaysNothing()
    {
        var subItem = FaultedSubItem(parentId: Guid.NewGuid());
        var input = InputFor(subItem);

        var outcome = await CreateService().RelayAsync(input, CancellationToken.None);

        outcome.ShouldBe(CrossDomainFaultBackupOutcome.Retry);
        await _gateway.DidNotReceiveWithAnyArgs().FaultAsync(default!, default);
        _logger.Messages.ShouldHaveSingleItem().ShouldContain("sub_item_names_another_parent");
    }

    [Fact]
    public async Task RelayAsync_WhenTheParentDomainAnswersAFailure_AsksForAnotherDelivery()
    {
        // No drop class: the parent answers success for every benign case, so a failure is never
        // "nothing to do". Not found, conflict, forbidden, unknown domain — all are delivered again.
        _gateway.FaultAsync(Arg.Any<SubFlowFaultedInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(Error.NotFound("remote_not_found", "no such route")));

        var outcome = await CreateService().RelayAsync(InputFor(FaultedSubItem(ParentId)), CancellationToken.None);

        outcome.ShouldBe(CrossDomainFaultBackupOutcome.Retry);
        _logger.EventIds.ShouldBe([40143]);
        _logger.Messages.ShouldHaveSingleItem().ShouldContain("remote_not_found");
    }

    [Fact]
    public async Task RelayAsync_WhenTheCallThrows_AsksForAnotherDelivery_InsteadOfThrowing()
    {
        // A transport policy timeout escapes the gateway's own catch; the endpoint must still answer
        // the one status the Inbox redelivers on.
        _gateway.FaultAsync(Arg.Any<SubFlowFaultedInput>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result>>(_ => throw new TimeoutException("policy timeout"));

        var outcome = await CreateService().RelayAsync(InputFor(FaultedSubItem(ParentId)), CancellationToken.None);

        outcome.ShouldBe(CrossDomainFaultBackupOutcome.Retry);
        _logger.Messages.ShouldHaveSingleItem().ShouldContain(nameof(TimeoutException));
    }

    [Fact]
    public async Task RelayAsync_WhenTheSubItemCannotBeRead_AsksForAnotherDelivery()
    {
        var input = InputFor(FaultedSubItem(ParentId));
        _repository.FindLeanByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<Task<Instance?>>(_ => throw new InvalidOperationException("database unavailable"));

        var outcome = await CreateService(stubSubItem: null).RelayAsync(input, CancellationToken.None);

        outcome.ShouldBe(CrossDomainFaultBackupOutcome.Retry);
        await _gateway.DidNotReceiveWithAnyArgs().FaultAsync(default!, default);
    }

    [Fact]
    public async Task RelayAsync_WhenTheBackupIsSwitchedOff_RelaysNothing_ReadsNothing_AndEndsTheDelivery()
    {
        var input = InputFor(FaultedSubItem(ParentId));

        var outcome = await CreateService(enabled: false).RelayAsync(input, CancellationToken.None);

        outcome.ShouldBe(CrossDomainFaultBackupOutcome.Disabled);
        await _repository.DidNotReceiveWithAnyArgs().FindLeanByIdAsync(default, default);
        await _gateway.DidNotReceiveWithAnyArgs().FaultAsync(default!, default);
        _logger.EventIds.ShouldBe([40145]);
    }

    private CrossDomainFaultBackupService CreateService(
        bool enabled = true,
        Instance? stubSubItem = null,
        DateTime? now = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        if (stubSubItem is not null)
            Stub(stubSubItem);

        var uowManager = Substitute.For<IUnitOfWorkManager>();
        uowManager.Begin(Arg.Any<UnitOfWorkOptions>()).Returns(_ => Substitute.For<IUnitOfWork>());

        return new CrossDomainFaultBackupService(
            _repository,
            _gateway,
            uowManager,
            Options.Create(new WorkflowExecutionOptions { CrossDomainFaultBackupEnabled = enabled }),
            _logger)
        {
            // Unit tests never wait for real: by default the fault is already past its head start.
            UtcNow = () => now ?? DateTime.UtcNow.AddMinutes(5),
            Delay = delay ?? ((_, _) => Task.CompletedTask)
        };
    }

    private void Stub(Instance subItem)
    {
        _repository.FindLeanByIdAsync(subItem.Id, Arg.Any<CancellationToken>()).Returns(subItem);
    }

    /// <summary>A SubFlow child of <paramref name="parentId"/> that has just faulted; also stubbed as the read.</summary>
    private Instance FaultedSubItem(Guid parentId)
    {
        var instance = SubItemOf(parentId, Guid.NewGuid());
        instance.Fault("child-domain");
        instance.ClearDomainEvents();
        Stub(instance);
        return instance;
    }

    /// <summary>A Busy SubFlow child of <paramref name="parentId"/>, as loaded from the database.</summary>
    private static Instance SubItemOf(Guid parentId, Guid id)
    {
        var instance = Instance.Create(id, "child-flow", "1.0.0", "child-key");
        instance.ExtraProperties[DomainConsts.MetaDataKeys.FlowType] = WorkflowType.SubFlow.Code;
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Id] = parentId.ToString();
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Domain] = ParentDomain;
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Flow] = "parent-flow";
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Version] = "1.0.0";
        instance.Busy();
        return instance;
    }

    /// <summary>The fault of <paramref name="subItem"/> as its event carries it: <c>FaultedAt</c> is its <c>CompletedAt</c>.</summary>
    private static SubFlowFaultedInput InputFor(Instance subItem, bool sync = false) => new()
    {
        InstanceId = ParentId,
        Domain = ParentDomain,
        Flow = "parent-flow",
        Version = "1.0.0",
        SubInstanceId = subItem.Id,
        FaultedState = "failed",
        FaultedAt = subItem.CompletedAt!.Value,
        Sync = sync
    };

    private sealed class RecordingLogger : ILogger<CrossDomainFaultBackupService>
    {
        public System.Collections.Generic.List<int> EventIds { get; } = [];
        public System.Collections.Generic.List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            EventIds.Add(eventId.Id);
            Messages.Add(formatter(state, exception));
        }
    }
}
