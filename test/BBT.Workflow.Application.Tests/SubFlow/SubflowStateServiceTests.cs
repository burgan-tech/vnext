using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Events;
using BBT.Aether.Uow;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Definitions;
using BBT.Workflow.ExceptionHandling;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.PostCommit.Relay;
using BBT.Workflow.Instances;
using BBT.Workflow.Instances.Events;
using BBT.Workflow.Logging;
using BBT.Workflow.SubFlow;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.SubFlow;

/// <summary>
/// Pins <see cref="SubflowStateService"/>: the per-sub-item lock it now shares with the three
/// terminal paths, the narrow load, the monotonic ordering guard, and the second post-commit relay
/// call site that carries the fast path up to the grandparent when this parent is itself a subflow.
/// </summary>
public sealed class SubflowStateServiceTests
{
    private const string Domain = "bank";
    private const string ParentFlow = "parent-flow";

    private readonly Mock<IUnitOfWorkManager> _uowManager = new();
    private readonly Mock<IUnitOfWork> _uow = new();
    private readonly Mock<IInstanceRepository> _instanceRepository = new();
    private readonly Mock<ITransitionLockScopeFactory> _lockScopeFactory = new();
    private readonly Mock<ITransitionLockScope> _lockScope = new();
    private readonly Mock<IPostCommitRelayDispatcher> _relayDispatcher = new();
    private readonly Mock<ILogger<SubflowStateService>> _logger = new();
    private readonly Mock<BBT.Workflow.SubFlow.PendingCorrelation.IPendingSubItemCorrelationStore> _pendingCorrelations = new();

    public SubflowStateServiceTests()
    {
        _uow.Setup(u => u.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _uow.Setup(u => u.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _uowManager.Setup(m => m.Begin(It.IsAny<UnitOfWorkOptions>())).Returns(_uow.Object);

        _lockScope.SetupGet(x => x.IsAcquired).Returns(true);
        _lockScope.Setup(x => x.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _lockScopeFactory
            .Setup(x => x.AcquireAsync(
                It.IsAny<string>(), It.IsAny<LockAcquireWait>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_lockScope.Object);
    }

    private SubflowStateService CreateSut() => new(
        _uowManager.Object,
        _instanceRepository.Object,
        _lockScopeFactory.Object,
        _relayDispatcher.Object,
        Options.Create(new WorkflowExecutionOptions()),
        _pendingCorrelations.Object,
        _logger.Object);

    /// <summary>
    /// A parent waiting on one child. <paramref name="asSubflow"/> makes the parent itself a subflow,
    /// which is what makes its own state write raise the grandparent's event.
    /// </summary>
    private static Instance CreateParent(out Guid subInstanceId, bool asSubflow = false)
    {
        subInstanceId = Guid.NewGuid();
        var parent = Instance.Create(Guid.NewGuid(), ParentFlow, "1.0.0", "parent-key");
        parent.ChangeState(StateFactory.CreateDefault("waiting-child", StateType.SubFlow));
        parent.AddCorrelation(InstanceCorrelation.Create(
            Guid.NewGuid(),
            parent.Id,
            "waiting-child",
            subInstanceId,
            SubFlowType.SubFlow.Code,
            Domain,
            "child-flow",
            "1.0.0"));

        if (asSubflow)
        {
            parent.ExtraProperties[DomainConsts.MetaDataKeys.FlowType] = WorkflowType.SubFlow.Code;
            parent.ExtraProperties[DomainConsts.MetaDataKeys.Id] = Guid.NewGuid().ToString();
            parent.ExtraProperties[DomainConsts.MetaDataKeys.Domain] = Domain;
            parent.ExtraProperties[DomainConsts.MetaDataKeys.Flow] = "grandparent-flow";
        }

        // Setup noise (correlation add, state change) is not what these tests measure.
        parent.ClearDomainEvents();
        return parent;
    }

    private void Loads(Instance parent, Guid subInstanceId) =>
        _instanceRepository
            .Setup(x => x.FindForSubflowStateChangeAsync(parent.Id, subInstanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(parent);

    private static SubFlowStateChangedInput Input(Guid parentId, Guid subInstanceId, DateTime changedAt) => new()
    {
        ParentInstanceId = parentId,
        SubInstanceId = subInstanceId,
        Domain = Domain,
        Flow = ParentFlow,
        Version = "1.0.0",
        NewState = "child-running",
        PreviousState = "child-start",
        NewStateType = StateType.Intermediate,
        NewStateSubType = StateSubType.None,
        ChangedAt = changedAt
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Missing_Correlation_Is_Redelivered_Only_While_The_Pending_Record_Exists(bool pending)
    {
        var parent = Instance.Create(Guid.NewGuid(), ParentFlow, "1.0.0", "parent-key");
        var subInstanceId = Guid.NewGuid();
        Loads(parent, subInstanceId);
        _pendingCorrelations
            .Setup(x => x.IsPendingAsync(parent.Id, subInstanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(pending);

        if (pending)
        {
            (await Should.ThrowAsync<SubItemCorrelationPendingException>(
                    () => CreateSut().UpdateParentStateAsync(Input(parent.Id, subInstanceId, DateTime.UtcNow))))
                .Code.ShouldBe(WorkflowErrorCodes.SubItemCorrelationPending);
        }
        else
        {
            await CreateSut().UpdateParentStateAsync(Input(parent.Id, subInstanceId, DateTime.UtcNow));
        }

        _instanceRepository.Verify(
            x => x.UpdateAsync(It.IsAny<Instance>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Applies_The_Change_And_Persists_The_Parent()
    {
        var parent = CreateParent(out var subInstanceId);
        Loads(parent, subInstanceId);
        var changedAt = DateTime.UtcNow;

        await CreateSut().UpdateParentStateAsync(Input(parent.Id, subInstanceId, changedAt));

        var correlation = parent.FindCorrelationBySubInstanceId(subInstanceId)!;
        correlation.SubFlowCurrentState.ShouldBe("child-running");
        correlation.SubFlowStateChangedAt.ShouldBe(changedAt);
        parent.GetEffectiveState.ShouldBe("child-running");
        _instanceRepository.Verify(
            x => x.UpdateAsync(parent, true, It.IsAny<CancellationToken>()), Times.Once);
        _uow.Verify(u => u.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// The lock key must be byte-for-byte the one <c>SubflowCompletionService</c> /
    /// <c>SubflowFaultService</c> / <c>SubflowCancellationService</c> take, or a state change and a
    /// terminal outcome for the same child stop excluding each other.
    /// </summary>
    [Fact]
    public async Task Takes_The_Same_Per_SubItem_Lock_Key_The_Terminal_Paths_Take()
    {
        var parent = CreateParent(out var subInstanceId);
        Loads(parent, subInstanceId);

        await CreateSut().UpdateParentStateAsync(Input(parent.Id, subInstanceId, DateTime.UtcNow));

        var expected = $"vnext:{Domain}:{ParentFlow}:{parent.Id}:sub:{subInstanceId:N}";
        _lockScopeFactory.Verify(
            x => x.AcquireAsync(expected, It.IsAny<LockAcquireWait>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// The span tags that tell which notification holds the per-sub-item lock and how it arrived: the
    /// sub-item's notification seq, the delivery path and the child's publish time.
    /// </summary>
    [Theory]
    [InlineData(false, "relay", false)]
    [InlineData(true, "inbox", false)]
    [InlineData(false, "start-response", true)]
    public async Task Tags_The_Span_With_Seq_Delivery_And_Publish_Time(bool backup, string delivery, bool startResponse)
    {
        var parent = CreateParent(out var subInstanceId);
        Loads(parent, subInstanceId);
        var changedAt = new DateTime(2026, 11, 29, 6, 0, 0, 123, DateTimeKind.Utc);
        var stopped = new List<System.Diagnostics.Activity>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            // The constant, not SubFlowActivityHelper.ActivitySource.Name: when this test is the first to
            // touch the helper, its static initializer creates the source, which asks this listener —
            // reading the field there re-enters the initializer and throws TypeInitializationException.
            ShouldListenTo = s => s.Name == TelemetryConstants.ActivitySources.SubFlow,
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { lock (stopped) stopped.Add(a); }
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        await CreateSut().UpdateParentStateAsync(
            Input(parent.Id, subInstanceId, changedAt) with
            {
                NotificationSeq = 1, IsBackupDelivery = backup, IsStartResponseDelivery = startResponse
            });

        System.Diagnostics.Activity span;
        lock (stopped)
            span = stopped.Single(a =>
                a.GetTagItem(TelemetryConstants.TagNames.SubflowInstanceId) is Guid id && id == subInstanceId);
        span.GetTagItem(TelemetryConstants.TagNames.SubflowNotificationSeq).ShouldBe(1L);
        span.GetTagItem(TelemetryConstants.TagNames.SubflowDelivery).ShouldBe(delivery);
        span.GetTagItem(TelemetryConstants.TagNames.SubflowChangedAt).ShouldBe("2026-11-29T06:00:00.1230000Z");
    }

    [Fact]
    public async Task Throws_And_Loads_Nothing_When_The_Lock_Is_Not_Acquired()
    {
        var parent = CreateParent(out var subInstanceId);
        Loads(parent, subInstanceId);
        _lockScope.SetupGet(x => x.IsAcquired).Returns(false);

        await Should.ThrowAsync<SubflowTerminalLockNotAcquiredException>(
            () => CreateSut().UpdateParentStateAsync(Input(parent.Id, subInstanceId, DateTime.UtcNow)));

        _instanceRepository.Verify(
            x => x.FindForSubflowStateChangeAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// The narrow loader exists because the default detail load pulls the whole instance-data
    /// history, unsplit, on the runtime's highest-volume subflow signal.
    /// </summary>
    [Fact]
    public async Task Uses_The_Narrow_Loader_And_Never_The_Full_Detail_Load()
    {
        var parent = CreateParent(out var subInstanceId);
        Loads(parent, subInstanceId);

        await CreateSut().UpdateParentStateAsync(Input(parent.Id, subInstanceId, DateTime.UtcNow));

        _instanceRepository.Verify(
            x => x.FindForSubflowStateChangeAsync(parent.Id, subInstanceId, It.IsAny<CancellationToken>()),
            Times.Once);
        _instanceRepository.Verify(
            x => x.FindAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Rejects_A_Stale_Event_Without_Persisting_Or_Relaying()
    {
        var parent = CreateParent(out var subInstanceId, asSubflow: true);
        var applied = DateTime.UtcNow;
        parent.FindCorrelationBySubInstanceId(subInstanceId)!.UpdateSubFlowState("newer", applied);
        Loads(parent, subInstanceId);

        await CreateSut().UpdateParentStateAsync(
            Input(parent.Id, subInstanceId, applied.AddMilliseconds(-5)));

        parent.FindCorrelationBySubInstanceId(subInstanceId)!.SubFlowCurrentState.ShouldBe("newer");
        _instanceRepository.Verify(
            x => x.UpdateAsync(It.IsAny<Instance>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _relayDispatcher.Verify(
            x => x.RelayAsync(It.IsAny<IReadOnlyList<DomainEventEnvelope>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// An equal timestamp is a duplicate delivery of the SAME event, not a reorder. Re-applying it is
    /// idempotent, and rejecting it would close the only recovery path a redelivery has — so the
    /// guard stays strictly-older, exactly as it was before the lock was introduced.
    /// </summary>
    [Fact]
    public async Task Accepts_A_Redelivery_Carrying_The_Same_Timestamp()
    {
        var parent = CreateParent(out var subInstanceId);
        var changedAt = DateTime.UtcNow;
        parent.FindCorrelationBySubInstanceId(subInstanceId)!.UpdateSubFlowState("child-running", changedAt);
        Loads(parent, subInstanceId);

        await CreateSut().UpdateParentStateAsync(Input(parent.Id, subInstanceId, changedAt));

        _instanceRepository.Verify(
            x => x.UpdateAsync(parent, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Skips_Everything_When_The_Correlation_Is_Already_Closed()
    {
        var parent = Instance.Create(Guid.NewGuid(), ParentFlow, "1.0.0", "parent-key");
        var subInstanceId = Guid.NewGuid();
        _instanceRepository
            .Setup(x => x.FindForSubflowStateChangeAsync(parent.Id, subInstanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(parent);

        await CreateSut().UpdateParentStateAsync(Input(parent.Id, subInstanceId, DateTime.UtcNow));

        _instanceRepository.Verify(
            x => x.UpdateAsync(It.IsAny<Instance>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _relayDispatcher.Verify(
            x => x.RelayAsync(It.IsAny<IReadOnlyList<DomainEventEnvelope>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// The depth ≥ 2 call site: when the parent is itself a subflow, its own write raises the
    /// grandparent's event, and those events go to the dispatcher after the commit so the fast path
    /// continues up the chain instead of dropping to broker latency one level up.
    /// </summary>
    [Fact]
    public async Task Relays_The_Grandparent_Event_When_The_Parent_Is_Itself_A_Subflow()
    {
        var parent = CreateParent(out var subInstanceId, asSubflow: true);
        Loads(parent, subInstanceId);

        IReadOnlyList<DomainEventEnvelope>? relayed = null;
        _relayDispatcher
            .Setup(x => x.RelayAsync(It.IsAny<IReadOnlyList<DomainEventEnvelope>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<DomainEventEnvelope> e, CancellationToken _) => relayed = e)
            .Returns(Task.CompletedTask);

        await CreateSut().UpdateParentStateAsync(Input(parent.Id, subInstanceId, DateTime.UtcNow));

        relayed.ShouldNotBeNull();
        relayed!.Select(e => e.Event).OfType<InstanceSubStateChangedEvent>()
            .ShouldContain(e => e.SubInstanceId == parent.Id && e.NewState == "child-running");
    }

    [Fact]
    public async Task Relays_Nothing_When_The_Parent_Is_Not_Itself_A_Subflow()
    {
        var parent = CreateParent(out var subInstanceId);
        Loads(parent, subInstanceId);

        IReadOnlyList<DomainEventEnvelope>? relayed = null;
        _relayDispatcher
            .Setup(x => x.RelayAsync(It.IsAny<IReadOnlyList<DomainEventEnvelope>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<DomainEventEnvelope> e, CancellationToken _) => relayed = e)
            .Returns(Task.CompletedTask);

        await CreateSut().UpdateParentStateAsync(Input(parent.Id, subInstanceId, DateTime.UtcNow));

        relayed.ShouldNotBeNull();
        relayed!.ShouldBeEmpty();
    }

    // ─── ordering by sequence, and the status the notification carries ───────

    private static SubFlowStateChangedInput Input(
        Guid parentId,
        Guid subInstanceId,
        DateTime changedAt,
        string? newStatus,
        long notificationSeq,
        string newState = "child-running") =>
        Input(parentId, subInstanceId, changedAt) with
        {
            NewState = newState,
            NewStatus = newStatus,
            NotificationSeq = notificationSeq
        };

    /// <summary>
    /// The sequence replaces the wall clock as the ordering authority. Here the stale delivery
    /// carries a NEWER timestamp and a LOWER sequence — exactly the shape two pods with skewed
    /// clocks produce — and it must still be rejected.
    /// </summary>
    [Fact]
    public async Task Rejects_A_Lower_Sequence_Even_When_Its_Timestamp_Looks_Newer()
    {
        var parent = CreateParent(out var subInstanceId);
        var applied = DateTime.UtcNow;
        parent.FindCorrelationBySubInstanceId(subInstanceId)!.UpdateSubFlowState("newer", applied, 7);
        Loads(parent, subInstanceId);

        await CreateSut().UpdateParentStateAsync(
            Input(parent.Id, subInstanceId, applied.AddSeconds(5), InstanceStatus.Active.Code, 6));

        parent.FindCorrelationBySubInstanceId(subInstanceId)!.SubFlowCurrentState.ShouldBe("newer");
        _instanceRepository.Verify(
            x => x.UpdateAsync(It.IsAny<Instance>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// The mirror of the case above and the reason the sequence exists: a legitimate notification
    /// whose clock runs behind the one already applied. Under the timestamp guard it was discarded,
    /// and when it was the one taking the ancestors OUT of Busy nothing later corrected it.
    /// </summary>
    [Fact]
    public async Task Accepts_A_Higher_Sequence_Even_When_Its_Timestamp_Looks_Older()
    {
        var parent = CreateParent(out var subInstanceId);
        var applied = DateTime.UtcNow;
        parent.FindCorrelationBySubInstanceId(subInstanceId)!.UpdateSubFlowState("older", applied, 3);
        Loads(parent, subInstanceId);

        await CreateSut().UpdateParentStateAsync(
            Input(parent.Id, subInstanceId, applied.AddSeconds(-5), InstanceStatus.Active.Code, 4));

        var correlation = parent.FindCorrelationBySubInstanceId(subInstanceId)!;
        correlation.SubFlowCurrentState.ShouldBe("child-running");
        correlation.SubFlowNotificationSeq.ShouldBe(4);
        _instanceRepository.Verify(
            x => x.UpdateAsync(parent, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Applies_The_Reported_Status_To_The_Parents_Projection()
    {
        var parent = CreateParent(out var subInstanceId);
        Loads(parent, subInstanceId);

        await CreateSut().UpdateParentStateAsync(
            Input(parent.Id, subInstanceId, DateTime.UtcNow, InstanceStatus.Active.Code, 1));

        parent.EffectiveStatus.ShouldBe(InstanceStatus.Active);
    }

    /// <summary>
    /// A notification with no status — an older publisher — must leave the projection alone rather
    /// than guess one.
    /// </summary>
    [Fact]
    public async Task Leaves_The_Projection_Alone_When_No_Status_Was_Reported()
    {
        var parent = CreateParent(out var subInstanceId);
        parent.SetEffectiveStatus(InstanceStatus.Busy);
        Loads(parent, subInstanceId);

        await CreateSut().UpdateParentStateAsync(
            Input(parent.Id, subInstanceId, DateTime.UtcNow, newStatus: null, notificationSeq: 1));

        parent.EffectiveStatus.ShouldBe(InstanceStatus.Busy);
    }

    /// <summary>
    /// The upward half of the release: when only the STATUS moved, the parent must still raise its
    /// own notification, or the walk stops one level below the instance the client is polling.
    /// </summary>
    [Fact]
    public async Task Raises_The_Grandparent_Notification_For_A_Status_Only_Change()
    {
        var parent = CreateParent(out var subInstanceId, asSubflow: true);
        var applied = DateTime.UtcNow;
        parent.FindCorrelationBySubInstanceId(subInstanceId)!.UpdateSubFlowState("child-running", applied, 1);
        parent.SetEffectiveState("child-running");
        parent.SetEffectiveStatus(InstanceStatus.Busy);
        parent.ClearDomainEvents();
        Loads(parent, subInstanceId);

        await CreateSut().UpdateParentStateAsync(
            Input(parent.Id, subInstanceId, applied, InstanceStatus.Active.Code, 2));

        parent.EffectiveStatus.ShouldBe(InstanceStatus.Active);
        _relayDispatcher.Verify(
            x => x.RelayAsync(
                It.Is<IReadOnlyList<DomainEventEnvelope>>(e => e.Count > 0),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// A delivery that carries no sequence is measured by the timestamp, even when the correlation
    /// already holds a watermark from a publisher that does. Comparing it against that watermark
    /// instead would drop every seq-less delivery for the rest of the correlation's life — which is
    /// what a rolling deploy produces (old and new runtime publishing side by side) and what a
    /// hand-driven sub/state call is. Found by vnext-example's AFreshSubStateDelivery_IsApplied.
    /// </summary>
    [Fact]
    public async Task Applies_A_Fresh_Delivery_That_Carries_No_Sequence_Even_With_A_Watermark_Set()
    {
        var parent = CreateParent(out var subInstanceId);
        var applied = DateTime.UtcNow;
        parent.FindCorrelationBySubInstanceId(subInstanceId)!.UpdateSubFlowState("older", applied, 5);
        Loads(parent, subInstanceId);

        await CreateSut().UpdateParentStateAsync(
            Input(parent.Id, subInstanceId, applied.AddSeconds(5), newStatus: null, notificationSeq: 0));

        parent.FindCorrelationBySubInstanceId(subInstanceId)!.SubFlowCurrentState.ShouldBe("child-running");
        _instanceRepository.Verify(
            x => x.UpdateAsync(parent, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// …and the watermark it does not carry is not lowered by it either: the next sequenced
    /// delivery is still ordered against the highest number seen.
    /// </summary>
    [Fact]
    public async Task A_Sequenceless_Delivery_Does_Not_Lower_The_Watermark()
    {
        var parent = CreateParent(out var subInstanceId);
        var applied = DateTime.UtcNow;
        var correlation = parent.FindCorrelationBySubInstanceId(subInstanceId)!;
        correlation.UpdateSubFlowState("older", applied, 5);
        Loads(parent, subInstanceId);

        await CreateSut().UpdateParentStateAsync(
            Input(parent.Id, subInstanceId, applied.AddSeconds(5), newStatus: null, notificationSeq: 0));

        correlation.SubFlowNotificationSeq.ShouldBe(5);
    }

    // ─── backup (Inbox) delivery: the lock-free already-applied check ─────────

    private static SubFlowStateChangedInput Backup(SubFlowStateChangedInput input) =>
        input with { IsBackupDelivery = true };

    private void Probes(Guid parentId, Guid subInstanceId, SubflowStateProbe? probe) =>
        _instanceRepository
            .Setup(x => x.ProbeSubflowStateAsync(parentId, subInstanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(probe);

    /// <summary>What the parent looks like after <paramref name="input"/> was committed.</summary>
    private static SubflowStateProbe AppliedProbe(SubFlowStateChangedInput input) => new(
        input.NewState,
        input.NewStateType,
        input.NewStateSubType,
        InstanceStatus.TryFromCode(input.NewStatus) ?? InstanceStatus.Active,
        HasOpenCorrelation: true,
        input.NewState,
        input.NotificationSeq,
        input.ChangedAt);

    private void VerifyNoLockNoLoadNoWrite()
    {
        _lockScopeFactory.Verify(
            x => x.AcquireAsync(It.IsAny<string>(), It.IsAny<LockAcquireWait>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _instanceRepository.Verify(
            x => x.FindForSubflowStateChangeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _instanceRepository.Verify(
            x => x.UpdateAsync(It.IsAny<Instance>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _relayDispatcher.Verify(
            x => x.RelayAsync(It.IsAny<IReadOnlyList<DomainEventEnvelope>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// The usual case: the post-commit relay already committed this exact notification, so the
    /// backup changes nothing — and must not contend for the lock the next relay needs.
    /// </summary>
    [Fact]
    public async Task A_Backup_Of_An_Already_Applied_Notification_Takes_No_Lock_And_Writes_Nothing()
    {
        var parentId = Guid.NewGuid();
        var subInstanceId = Guid.NewGuid();
        var input = Backup(Input(parentId, subInstanceId, DateTime.UtcNow, newStatus: "A", notificationSeq: 7));
        Probes(parentId, subInstanceId, AppliedProbe(input));

        await CreateSut().UpdateParentStateAsync(input);

        VerifyNoLockNoLoadNoWrite();
    }

    /// <summary>Same predicate as the locked path: a lower sequence is stale, lock or no lock.</summary>
    [Fact]
    public async Task A_Stale_Backup_Is_Dropped_Without_The_Lock()
    {
        var parentId = Guid.NewGuid();
        var subInstanceId = Guid.NewGuid();
        var input = Backup(Input(parentId, subInstanceId, DateTime.UtcNow, newStatus: null, notificationSeq: 3));
        Probes(parentId, subInstanceId, AppliedProbe(input) with { SubFlowNotificationSeq = 5, EffectiveState = "later" });

        await CreateSut().UpdateParentStateAsync(input);

        VerifyNoLockNoLoadNoWrite();
    }

    /// <summary>
    /// Same sequence but the parent does not carry the values: the first apply is not what the rows
    /// show (or something moved them since), so the locked path decides — it owns every write.
    /// </summary>
    [Fact]
    public async Task A_Backup_Whose_Projection_Differs_Takes_The_Locked_Path_And_Applies()
    {
        var parent = CreateParent(out var subInstanceId);
        Loads(parent, subInstanceId);
        var input = Backup(Input(parent.Id, subInstanceId, DateTime.UtcNow, newStatus: null, notificationSeq: 0));
        Probes(parent.Id, subInstanceId, AppliedProbe(input) with { EffectiveState = "something-else" });

        await CreateSut().UpdateParentStateAsync(input);

        parent.GetEffectiveState.ShouldBe("child-running");
        _instanceRepository.Verify(
            x => x.UpdateAsync(parent, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// A child with no correlation at all is a genuine not-found, and those answers stay the locked
    /// path's: the probe only short-circuits what the locked path would also leave unwritten.
    /// </summary>
    [Fact]
    public async Task A_Backup_With_No_Correlation_At_All_Falls_Through_To_The_Locked_Path()
    {
        var parent = CreateParent(out var subInstanceId);
        Loads(parent, subInstanceId);
        var input = Backup(Input(parent.Id, subInstanceId, DateTime.UtcNow));
        Probes(parent.Id, subInstanceId, AppliedProbe(input) with { HasOpenCorrelation = false, HasClosedCorrelation = false });

        await CreateSut().UpdateParentStateAsync(input);

        _instanceRepository.Verify(
            x => x.FindForSubflowStateChangeAsync(parent.Id, subInstanceId, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// The late backup this channel produced most: its child's terminal settlement already closed the
    /// correlation. The locked path would load, find nothing open and write nothing — after contending
    /// for the lock with that settlement. Dropped before the lock instead.
    /// </summary>
    [Fact]
    public async Task A_Backup_For_A_Closed_Correlation_Is_Dropped_Without_The_Lock()
    {
        var parentId = Guid.NewGuid();
        var subInstanceId = Guid.NewGuid();
        var input = Backup(Input(parentId, subInstanceId, DateTime.UtcNow, newStatus: "A", notificationSeq: 4));
        Probes(parentId, subInstanceId, AppliedProbe(input) with { HasOpenCorrelation = false, HasClosedCorrelation = true });

        await CreateSut().UpdateParentStateAsync(input);

        VerifyNoLockNoLoadNoWrite();
    }

    // ─── terminal Completed: superseded by the terminal event ─────────────────

    /// <summary>
    /// The child's terminal Completed status is the terminal event's to settle. Neither delivery
    /// path reads, locks or writes for it — not the relay (which the dispatcher no longer even
    /// sends), and not the backup, which could otherwise win the race against the terminal
    /// settlement and project a finished child onto a parent about to resume.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Terminal_Completed_Notification_Is_Dropped_Before_Any_Read_Or_Lock(bool backup)
    {
        var parentId = Guid.NewGuid();
        var subInstanceId = Guid.NewGuid();
        var input = Input(parentId, subInstanceId, DateTime.UtcNow, newStatus: "C", notificationSeq: 9, newState: "done");
        if (backup)
            input = Backup(input);

        await CreateSut().UpdateParentStateAsync(input);

        VerifyNoLockNoLoadNoWrite();
        _instanceRepository.Verify(
            x => x.ProbeSubflowStateAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>Only Completed is superseded; any other reported status still applies.</summary>
    [Fact]
    public async Task A_Non_Terminal_Status_Still_Applies()
    {
        var parent = CreateParent(out var subInstanceId);
        Loads(parent, subInstanceId);

        await CreateSut().UpdateParentStateAsync(
            Input(parent.Id, subInstanceId, DateTime.UtcNow, newStatus: "A", notificationSeq: 1));

        parent.GetEffectiveState.ShouldBe("child-running");
        _instanceRepository.Verify(
            x => x.UpdateAsync(parent, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// A notification without a recognisable status (an older publisher, an empty or unknown code) is
    /// not treated as terminal: it keeps the old handling and takes the locked path.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("X")]
    public async Task A_Notification_Without_A_Known_Status_Keeps_The_Locked_Path(string? newStatus)
    {
        var parent = CreateParent(out var subInstanceId);
        Loads(parent, subInstanceId);

        await CreateSut().UpdateParentStateAsync(
            Input(parent.Id, subInstanceId, DateTime.UtcNow, newStatus: newStatus, notificationSeq: 1, newState: "done"));

        _lockScopeFactory.Verify(
            x => x.AcquireAsync(It.IsAny<string>(), It.IsAny<LockAcquireWait>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _instanceRepository.Verify(
            x => x.FindForSubflowStateChangeAsync(parent.Id, subInstanceId, It.IsAny<CancellationToken>()),
            Times.Once);
        parent.GetEffectiveState.ShouldBe("done");
    }

    /// <summary>The relay is almost always first; it must not pay an extra read per level.</summary>
    [Fact]
    public async Task A_Relay_Delivery_Never_Probes()
    {
        var parent = CreateParent(out var subInstanceId);
        Loads(parent, subInstanceId);

        await CreateSut().UpdateParentStateAsync(Input(parent.Id, subInstanceId, DateTime.UtcNow));

        _instanceRepository.Verify(
            x => x.ProbeSubflowStateAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// The holder of the lock was the relay applying this very notification: once it committed, the
    /// backup answers instead of throwing into a broker redelivery cycle.
    /// </summary>
    [Fact]
    public async Task A_Backup_That_Loses_The_Lock_To_The_Same_Notification_Does_Not_Throw()
    {
        var parentId = Guid.NewGuid();
        var subInstanceId = Guid.NewGuid();
        var input = Backup(Input(parentId, subInstanceId, DateTime.UtcNow, newStatus: null, notificationSeq: 4));
        _instanceRepository
            .SetupSequence(x => x.ProbeSubflowStateAsync(parentId, subInstanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AppliedProbe(input) with { SubFlowNotificationSeq = 3, EffectiveState = "before" })
            .ReturnsAsync(AppliedProbe(input));
        _lockScope.SetupGet(x => x.IsAcquired).Returns(false);

        await CreateSut().UpdateParentStateAsync(input);

        _instanceRepository.Verify(
            x => x.FindForSubflowStateChangeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>A lost lock with the change still unapplied keeps throwing, so the Inbox redelivers.</summary>
    [Fact]
    public async Task A_Backup_That_Loses_The_Lock_With_The_Change_Unapplied_Still_Throws()
    {
        var parentId = Guid.NewGuid();
        var subInstanceId = Guid.NewGuid();
        var input = Backup(Input(parentId, subInstanceId, DateTime.UtcNow, newStatus: null, notificationSeq: 4));
        Probes(parentId, subInstanceId, AppliedProbe(input) with { SubFlowNotificationSeq = 3, EffectiveState = "before" });
        _lockScope.SetupGet(x => x.IsAcquired).Returns(false);

        await Should.ThrowAsync<SubflowTerminalLockNotAcquiredException>(
            () => CreateSut().UpdateParentStateAsync(input));
    }

    /// <summary>
    /// The state channel waits on its own short backoff; at the terminal paths' 120 ms base the first
    /// retry alone slept 120–240 ms however briefly the lock was held.
    /// </summary>
    [Fact]
    public async Task Waits_With_The_State_Lock_Backoff_Not_The_Terminal_One()
    {
        var parent = CreateParent(out var subInstanceId);
        Loads(parent, subInstanceId);
        var options = new WorkflowExecutionOptions();

        await CreateSut().UpdateParentStateAsync(Input(parent.Id, subInstanceId, DateTime.UtcNow));

        _lockScopeFactory.Verify(x => x.AcquireAsync(
            It.IsAny<string>(),
            options.SubItemStateLockRetry.ToLockAcquireWait(),
            It.IsAny<CancellationToken>()), Times.Once);
        options.SubItemStateLockRetry.ToLockAcquireWait()
            .ShouldNotBe(options.SubItemTerminalLockRetry.ToLockAcquireWait());
    }
}
