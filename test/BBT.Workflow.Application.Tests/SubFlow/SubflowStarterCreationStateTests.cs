using System;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Results;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Gateway;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting;
using BBT.Workflow.SubFlow;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.SubFlow;

/// <summary>
/// N1: a cross-domain SubFlow child's creation-time <c>sub:state-changed</c> travels the outbox alone, on
/// the child domain's topic, and that domain's Inbox drops it — the parent lives elsewhere. When the child
/// publishes nothing after it (it rests in Busy), the parent applies the creation state the child reports
/// on its start response. Only then: a same-domain child's Inbox delivers it, and a later notification was
/// relayed across the boundary.
/// </summary>
public class SubflowStarterCreationStateTests
{
    private const string ParentDomain = "core";
    private const string ChildDomain = "partner";

    private readonly IInstanceCommandGateway _gateway = Substitute.For<IInstanceCommandGateway>();
    private readonly IRuntimeInfoProvider _runtime = Substitute.For<IRuntimeInfoProvider>();
    private readonly Guid _childId = Guid.NewGuid();

    public SubflowStarterCreationStateTests()
    {
        _runtime.IsDomainMatch(ParentDomain).Returns(true);
        _runtime.IsDomainMatch(ChildDomain).Returns(false);
        _gateway.UpdateSubFlowStateAsync(Arg.Any<SubFlowStateChangedInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Ok());
    }

    private static SubStateSnapshot Snapshot(long seq) => new()
    {
        State = "held",
        StateType = StateType.Initial,
        StateSubType = StateSubType.Busy,
        Status = InstanceStatus.Busy.Code,
        NotificationSeq = seq,
        ChangedAt = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc)
    };

    private async Task<(Result<string?> Result, Instance Parent)> StartAsync(
        string childDomain, SubStateSnapshot? snapshot, bool withRuntime = true)
    {
        var starter = new SubflowStarter(_gateway, new ConfigurationBuilder().Build(),
            Substitute.For<IScriptEngine>(), Substitute.For<ILogger<SubflowStarter>>(),
            runtimeInfoProvider: withRuntime ? _runtime : null);
        var workflow = WorkflowFactory.CreateDefault();
        var parent = Instance.Create(Guid.NewGuid(), workflow.Key, workflow.Version, "parent");
        var state = StateFactory.CreateDefault("child", StateType.SubFlow);
        state.SetSubFlow("S", new Reference("child-flow", childDomain, "sys-flows", "1.0"), null!, null);
        var correlation = InstanceCorrelation.Create(Guid.NewGuid(), parent.Id, state.Key,
            _childId, "S", childDomain, "child-flow", "1.0");
        _gateway.StartSubAsync(Arg.Any<StartInstanceInput>(), Arg.Any<CancellationToken>())
            .Returns(Result<StartInstanceOutput>.Ok(new StartInstanceOutput
            {
                Id = _childId,
                Status = InstanceStatus.Busy,
                FlowVersion = "1.0.0",
                SubState = snapshot
            }));

        var result = await starter.StartAsync(workflow, parent, state,
            TransitionFactory.CreateDefault(), correlation, null!, ExecMode.Sync);
        return (result, parent);
    }

    [Fact]
    public async Task CrossDomainChild_ThatPublishedOnlyItsCreation_HasItAppliedToTheParent()
    {
        var (result, parent) = await StartAsync(ChildDomain, Snapshot(seq: 1));

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBe("1.0.0");
        await _gateway.Received(1).UpdateSubFlowStateAsync(
            Arg.Is<SubFlowStateChangedInput>(i =>
                i.ParentInstanceId == parent.Id &&
                i.SubInstanceId == _childId &&
                i.Domain == WorkflowFactory.CreateDefault().Domain &&
                i.NewState == "held" &&
                i.NewStateType == StateType.Initial &&
                i.NewStateSubType == StateSubType.Busy &&
                i.NewStatus == InstanceStatus.Busy.Code &&
                i.NotificationSeq == 1 &&
                i.IsStartResponseDelivery &&
                !i.IsBackupDelivery),
            Arg.Any<CancellationToken>());
    }

    /// <summary>Same domain: the child's Inbox delivers the creation notification, so nothing extra runs.</summary>
    [Fact]
    public async Task SameDomainChild_IsLeftToTheInbox()
    {
        await StartAsync(ParentDomain, Snapshot(seq: 1));

        await _gateway.DidNotReceive().UpdateSubFlowStateAsync(
            Arg.Any<SubFlowStateChangedInput>(), Arg.Any<CancellationToken>());
    }

    /// <summary>A later notification came from a settlement, whose relay already crossed the boundary.</summary>
    [Fact]
    public async Task CrossDomainChild_ThatPublishedAgain_IsLeftToItsRelay()
    {
        await StartAsync(ChildDomain, Snapshot(seq: 2));

        await _gateway.DidNotReceive().UpdateSubFlowStateAsync(
            Arg.Any<SubFlowStateChangedInput>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A child whose start hop landed in a finish state publishes no terminal notification, so its
    /// counter is still the creation's 1 while the snapshot reports the finished child. That Completed
    /// status belongs to the child's terminal event; the start response does not apply it.
    /// </summary>
    [Fact]
    public async Task CrossDomainChild_ThatStartedIntoAFinishState_IsLeftToItsTerminalEvent()
    {
        var finished = Snapshot(seq: 1);
        finished.State = "done";
        finished.StateType = StateType.Finish;
        finished.StateSubType = StateSubType.Success;
        finished.Status = InstanceStatus.Completed.Code;

        var (result, _) = await StartAsync(ChildDomain, finished);

        result.IsSuccess.ShouldBeTrue();
        await _gateway.DidNotReceive().UpdateSubFlowStateAsync(
            Arg.Any<SubFlowStateChangedInput>(), Arg.Any<CancellationToken>());
    }

    /// <summary>An older child runtime answers without the field: the parent behaves as before.</summary>
    [Fact]
    public async Task ChildRuntimeWithoutTheField_AppliesNothing()
    {
        var (result, _) = await StartAsync(ChildDomain, snapshot: null);

        result.IsSuccess.ShouldBeTrue();
        await _gateway.DidNotReceive().UpdateSubFlowStateAsync(
            Arg.Any<SubFlowStateChangedInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithoutARuntimeInfoProvider_AppliesNothing()
    {
        await StartAsync(ChildDomain, Snapshot(seq: 1), withRuntime: false);

        await _gateway.DidNotReceive().UpdateSubFlowStateAsync(
            Arg.Any<SubFlowStateChangedInput>(), Arg.Any<CancellationToken>());
    }

    // ── the child side: what the start response carries ────────────────────────

    private static Instance SubFlowChild()
    {
        var instance = Instance.Create(Guid.NewGuid(), "child-flow", "1.0.0", "child");
        instance.ExtraProperties[DomainConsts.MetaDataKeys.FlowType] = WorkflowType.SubFlow.Code;
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Id] = Guid.NewGuid().ToString();
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Domain] = ParentDomain;
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Flow] = "parent-flow";
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Version] = "1.0.0";
        return instance;
    }

    /// <summary>
    /// A child born resting in a Busy-subtype initial state: the snapshot is exactly what its creation
    /// flush published.
    /// </summary>
    [Fact]
    public void Snapshot_CarriesTheChildsCreationNotification()
    {
        var child = SubFlowChild();
        var held = State.Create("held", StateType.Initial, StateSubType.Busy, VersionStrategy.IncreaseMinor.Code);
        child.ChangeState(held);
        child.PublishPendingSubStateChange();

        var snapshot = SubStateSnapshot.From(child);

        snapshot.ShouldNotBeNull();
        snapshot.State.ShouldBe("held");
        snapshot.StateType.ShouldBe(StateType.Initial);
        snapshot.StateSubType.ShouldBe(StateSubType.Busy);
        snapshot.Status.ShouldBe(InstanceStatus.Busy.Code);
        snapshot.NotificationSeq.ShouldBe(1);
    }

    [Fact]
    public void Snapshot_IsNull_ForAChildThatPublishedNothing()
    {
        var child = SubFlowChild();
        child.ChangeState(StateFactory.CreateDefault("start", StateType.Initial));

        SubStateSnapshot.From(child).ShouldBeNull();
    }

    [Fact]
    public void Snapshot_IsNull_ForARootInstance()
    {
        var root = Instance.Create(Guid.NewGuid(), "flow", "1.0.0", "root");
        root.ChangeState(StateFactory.CreateDefault("start", StateType.Initial));
        root.PublishPendingSubStateChange();

        SubStateSnapshot.From(root).ShouldBeNull();
        SubStateSnapshot.From(null).ShouldBeNull();
    }

    /// <summary>The child has started; a failed apply is logged, never turned into a failed start.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedApply_DoesNotFailTheStart(bool throws)
    {
        if (throws)
            _gateway.UpdateSubFlowStateAsync(Arg.Any<SubFlowStateChangedInput>(), Arg.Any<CancellationToken>())
                .ThrowsAsync(new InvalidOperationException("remote down"));
        else
            _gateway.UpdateSubFlowStateAsync(Arg.Any<SubFlowStateChangedInput>(), Arg.Any<CancellationToken>())
                .Returns(Result.Fail(Error.Transient("lock", "lock not acquired")));

        var (result, _) = await StartAsync(ChildDomain, Snapshot(seq: 1));

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBe("1.0.0");
    }
}
