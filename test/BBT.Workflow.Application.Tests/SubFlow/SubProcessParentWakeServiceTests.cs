using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Clock;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Services;
using BBT.Workflow.Instances;
using BBT.Workflow.SubFlow;
using BBT.Workflow.Shared;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.SubFlow;

/// <summary>
/// vnext#1259 — the SubProcess wake: it re-evaluates the automatic transitions of the state the parent rests in when a
/// child that state waits on ended, never beside a hop that owns the parent, and settles exactly the ends it covered.
/// </summary>
public sealed class SubProcessParentWakeServiceTests
{
    private const string Domain = "bank";
    private const string Flow = "parent-flow";
    private const string Version = "1.0.0";
    private const string Gate = "gate";
    private const string Child = "child-flow";

    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    private readonly IUnitOfWorkManager _uowManager = Substitute.For<IUnitOfWorkManager>();
    private readonly IInstanceRepository _instances = Substitute.For<IInstanceRepository>();
    private readonly IInstanceCorrelationRepository _correlations = Substitute.For<IInstanceCorrelationRepository>();
    private readonly IComponentCacheStore _components = Substitute.For<IComponentCacheStore>();
    private readonly IWorkflowExecutionService _execution = Substitute.For<IWorkflowExecutionService>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly Guid _parentId = Guid.NewGuid();

    public SubProcessParentWakeServiceTests()
    {
        _uowManager.Begin(Arg.Any<UnitOfWorkOptions>()).Returns(_ => Substitute.For<IUnitOfWork>());
        _clock.UtcNow.Returns(Now);
        _components.GetFlowAsync(Domain, Flow, Version, Arg.Any<CancellationToken>())
            .Returns(Result<Definitions.Workflow>.Ok(ParentFlow()));
        _correlations.TryMarkSettledAsync(Arg.Any<Guid>(), Arg.Any<SubItemTerminalOutcome>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _execution.ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput()));
    }

    [Fact]
    public async Task NothingOwed_ReadsNothingElse()
    {
        Owed();

        await Service().WakeAsync(Request());

        await _instances.DidNotReceive().GetSubProcessWakeSnapshotAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _execution.DidNotReceive().ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("C")]
    [InlineData("F")]
    [InlineData("P")]
    public async Task AnEndedParent_SettlesEveryEnd_AndEvaluatesNothing(string status)
    {
        var ends = Owed(End(Child), End("other-flow"));
        Parent(InstanceStatus.FromCode(status), Gate);

        await Service().WakeAsync(Request());

        await VerifySettledAsync(ends);
        await _execution.DidNotReceive().ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EndsTheCurrentStateDoesNotWaitOn_AreSettled_WithoutAnEvaluation()
    {
        // The parent rests elsewhere: a later hop into the gate reads these ends, already closed, at its own step 80.
        var ends = Owed(End(Child));
        Parent(InstanceStatus.Active, "somewhere-else");

        await Service().WakeAsync(Request());

        await VerifySettledAsync(ends);
        await _execution.DidNotReceive().ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnActiveGate_IsEvaluatedAsANonOwningResume_ThenItsEndsAreSettled()
    {
        var watched = End(Child);
        var unwatched = End("other-flow");
        Owed(watched, unwatched);
        Parent(InstanceStatus.Active, Gate);
        WorkflowExecutionContext? evaluation = null;
        _execution.ExecuteTransitionAsync(Arg.Do<WorkflowExecutionContext>(c => evaluation = c), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput()));

        await Service().WakeAsync(Request());

        evaluation.ShouldNotBeNull();
        evaluation.Mode.ShouldBe(ExecMode.Resume);
        evaluation.Execution!.ResumeFrom.ShouldBe(LifecycleOrder.ClearBusyOnResumeStep);
        evaluation.Execution.IsSubProcessWake.ShouldBeTrue();
        evaluation.Execution.SubProcessWakeState.ShouldBe(Gate);
        evaluation.Execution.IsSubFlowResume.ShouldBeFalse(); // never the S resume (it skips admission)
        evaluation.Actor.ShouldBe(ExecutionActor.System);
        evaluation.InstanceId.ShouldBe(_parentId.ToString());
        evaluation.WorkflowVersion.ShouldBe(Version);
        await VerifySettledAsync(watched, unwatched);
    }

    [Fact]
    public async Task AParkedGate_IsEvaluated()
    {
        var ends = Owed(End(Child));
        Parent(InstanceStatus.Busy, Gate, parked: true);

        await Service().WakeAsync(Request());

        await _execution.Received(1).ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>());
        await VerifySettledAsync(ends);
    }

    [Fact]
    public async Task ABusyParentWithoutTheParkedMarker_IsOwnedByAHop_TheWakeDefersAndSettlesNothing()
    {
        // "Cannot run while the parent is Busy in a hop": the owner re-checks the unsettled ends once it comes to rest.
        Owed(End(Child));
        Parent(InstanceStatus.Busy, Gate, parked: false);

        await Service().WakeAsync(Request());

        await _execution.DidNotReceive().ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>());
        await VerifyNothingSettledAsync();
    }

    [Fact]
    public async Task AParentAnOpenSubFlowOwns_DefersToTheSubFlowsResume()
    {
        Owed(End(Child));
        Parent(InstanceStatus.Busy, Gate, parked: true, openSubFlow: true);

        await Service().WakeAsync(Request());

        await _execution.DidNotReceive().ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>());
        await VerifyNothingSettledAsync();
    }

    [Fact]
    public async Task AWinnerDeferredBecauseAHopTookTheParent_LeavesTheEndsOwed()
    {
        Owed(End(Child));
        Parent(InstanceStatus.Active, Gate);
        _execution.ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                SubProcessWakeScope.Current!.RecordDeferred();
                return Result<TransitionOutput>.Ok(new TransitionOutput());
            });

        await Service().WakeAsync(Request());

        await VerifyNothingSettledAsync();
    }

    [Fact]
    public async Task AWinnerDeferredBecauseTheParentEndedInBetween_SettlesTheEnds()
    {
        // The parent was Active in the gate at the snapshot and ended before the handoff (the reserve skips a terminal
        // row): no owner will come to rest and re-check, so the deferral settles the ends itself.
        var ends = Owed(End(Child));
        _instances.GetSubProcessWakeSnapshotAsync(_parentId, Arg.Any<CancellationToken>())
            .Returns(
                new SubProcessWakeSnapshot(_parentId, InstanceStatus.Active, Gate, Version, false, false),
                new SubProcessWakeSnapshot(_parentId, InstanceStatus.Completed, "done", Version, false, false));
        _execution.ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                SubProcessWakeScope.Current!.RecordDeferred();
                return Result<TransitionOutput>.Ok(new TransitionOutput());
            });

        await Service().WakeAsync(Request());

        await VerifySettledAsync(ends);
    }

    [Fact]
    public async Task AWinnerHandedOff_SettlesItsEnds_AndLooksAgainForEndsThatClosedWhileItsChainRan()
    {
        var first = End(Child);
        var later = End(Child);
        _correlations.GetUnsettledEndedSubProcessesAsync(_parentId, Arg.Any<CancellationToken>())
            .Returns([first], [later], []);
        Parent(InstanceStatus.Active, Gate);
        _execution.ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                SubProcessWakeScope.Current!.RecordHandedOff();
                return Result<TransitionOutput>.Ok(new TransitionOutput());
            });

        await Service().WakeAsync(Request());

        await _execution.Received(2).ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>());
        await VerifySettledAsync(first, later);
    }

    [Fact]
    public async Task AParentThatEndedDuringTheEvaluation_SettlesTheEnds()
    {
        var ends = Owed(End(Child));
        Parent(InstanceStatus.Active, Gate);
        _execution.ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Fail(Error.Validation(WorkflowErrorCodes.InstanceCompleted, "ended")));

        await Service().WakeAsync(Request());

        await VerifySettledAsync(ends);
    }

    [Fact]
    public async Task AFailedEvaluation_Throws_AndLeavesTheEndsOwedForARedelivery()
    {
        Owed(End(Child));
        Parent(InstanceStatus.Active, Gate);
        _execution.ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Fail(Error.Failure("Boom:1", "rule crashed")));

        await Should.ThrowAsync<SubProcessWakeFailedException>(() => Service().WakeAsync(Request()));

        await VerifyNothingSettledAsync();
    }

    [Fact]
    public async Task AWakeForAParentAlreadyBeingWokenInThisFlow_StandsAside()
    {
        Owed(End(Child));

        using (SubProcessWakeScope.Begin(_parentId))
        {
            await Service().WakeAsync(Request());
        }

        await _correlations.DidNotReceive().GetUnsettledEndedSubProcessesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AWakeWhoseEveryPassHandsOff_FailsForARedelivery_AfterItsLastPass()
    {
        // Each winner chain ended another child: the wake gives up after its last pass, and fails rather than return —
        // returning would acknowledge the delivery with owed ends and no trigger left.
        _correlations.GetUnsettledEndedSubProcessesAsync(_parentId, Arg.Any<CancellationToken>())
            .Returns(_ => new List<InstanceCorrelation> { End(Child) });
        Parent(InstanceStatus.Active, Gate);
        _execution.ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                SubProcessWakeScope.Current!.RecordHandedOff();
                return Result<TransitionOutput>.Ok(new TransitionOutput());
            });

        var failure = await Should.ThrowAsync<SubProcessWakeFailedException>(() => Service().WakeAsync(Request()));

        failure.ErrorCode.ShouldBe("pass-limit");
        await _execution.Received(5).ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RestRecheck_OfAParkedGate_Wakes()
    {
        var ends = Owed(End(Child));
        Parent(InstanceStatus.Busy, Gate, parked: true);

        await Service().AfterRestAsync(Request());

        await _execution.Received(1).ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>());
        await VerifySettledAsync(ends);
    }

    [Fact]
    public async Task RestRecheck_OfAParentThatCameToRestElsewhere_SettlesTheEndsADeferredWakeLeft()
    {
        // A wake deferred while the owner held the parent; the owner then moved it to a state that waits on nothing. The
        // ends are settled (a later hop into the gate reads them, already closed) instead of staying owed.
        var ends = Owed(End(Child));
        Parent(InstanceStatus.Active, "somewhere");

        await Service().AfterRestAsync(Request());

        await VerifySettledAsync(ends);
        await _execution.DidNotReceive().ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RestRecheck_InsideAWakeOfTheSameParent_StandsAside_TheWakeLoopsItself()
    {
        Owed(End(Child));

        using (SubProcessWakeScope.Begin(_parentId))
        {
            await Service().AfterRestAsync(Request());
        }

        await _correlations.DidNotReceive().GetUnsettledEndedSubProcessesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RestRecheck_NeverThrows_TheChainAlreadyCommitted()
    {
        Owed(End(Child));
        Parent(InstanceStatus.Active, Gate);
        _execution.ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Throws(new InvalidOperationException("boom"));

        await Should.NotThrowAsync(() => Service().AfterRestAsync(Request()));
    }

    [Theory]
    [InlineData(true, Gate, true)]          // rests in the gate
    [InlineData(true, "somewhere", true)]   // rests elsewhere: an end deferred while it owned the parent is still owed
    [InlineData(false, Gate, false)]        // a non-owner caused no deferral
    public void NeedsRestRecheck_AsksOnlyOwnersOfAFlowThatOptsIn(bool ownsStatus, string state, bool expected) =>
        SubProcessWakeRules.NeedsRestRecheck(Rested(ownsStatus, state)).ShouldBe(expected);

    [Fact]
    public void NeedsRestRecheck_IsFalse_ForAFlowThatDoesNotOptIn()
    {
        var plain = WorkflowFactory.CreateDefault(Flow, Domain, Version);
        plain.AddState(StateFactory.CreateDefault(Gate, StateType.Intermediate));

        SubProcessWakeRules.NeedsRestRecheck(Rested(ownsStatus: true, state: Gate, plain)).ShouldBeFalse();
    }

    // ── plumbing ─────────────────────────────────────────────────────────────

    private SubProcessParentWakeService Service() => new(
        _uowManager, _instances, _correlations, _components, _execution, _clock,
        Substitute.For<ILogger<SubProcessParentWakeService>>());

    private SubProcessWakeRequest Request() => new(Domain, Flow, _parentId);

    private static Definitions.Workflow ParentFlow()
    {
        var workflow = WorkflowFactory.CreateDefault(Flow, Domain, Version);
        var gate = StateFactory.CreateDefault(Gate, StateType.Intermediate);
        gate.AddTransition(Transition.Create("all-done", null, "done", TriggerType.Automatic, "Patch"));
        gate.SetWakeOnSubProcessEnd(Child);
        workflow.AddState(gate);
        workflow.AddState(StateFactory.CreateDefault("somewhere", StateType.Intermediate));
        return workflow;
    }

    private InstanceCorrelation End(string childFlow)
    {
        var correlation = InstanceCorrelation.Create(
            Guid.NewGuid(), _parentId, "spawning", Guid.NewGuid(), SubFlowType.SubProcess.Code, Domain, childFlow, "1.0.0");
        correlation.ApplyTerminalOutcome(SubItemTerminalOutcome.Completed, Now.AddSeconds(-1));
        return correlation;
    }

    private InstanceCorrelation[] Owed(params InstanceCorrelation[] ends)
    {
        _correlations.GetUnsettledEndedSubProcessesAsync(_parentId, Arg.Any<CancellationToken>())
            .Returns(ends.ToList(), new List<InstanceCorrelation>());
        return ends;
    }

    private void Parent(InstanceStatus status, string state, bool parked = false, bool openSubFlow = false) =>
        _instances.GetSubProcessWakeSnapshotAsync(_parentId, Arg.Any<CancellationToken>())
            .Returns(new SubProcessWakeSnapshot(_parentId, status, state, Version, parked, openSubFlow));

    private TransitionExecutionContext Rested(bool ownsStatus, string state, Definitions.Workflow? flow = null)
    {
        var workflow = flow ?? ParentFlow();
        var instance = Instance.Create(_parentId, Flow, Version);
        instance.ChangeState(workflow.FindState(state)!);
        return new TransitionExecutionContext
        {
            InstanceId = _parentId,
            Domain = Domain,
            WorkflowKey = Flow,
            TransitionKey = "all-done",
            Trigger = TriggerType.Automatic,
            Actor = ExecutionActor.System,
            CorrelationId = Guid.NewGuid().ToString("N"),
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Workflow = workflow,
            Instance = instance,
            Headers = new Dictionary<string, string?>(),
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16],
            OwnsStatus = ownsStatus
        };
    }

    private async Task VerifySettledAsync(params InstanceCorrelation[] ends)
    {
        foreach (var end in ends)
        {
            await _correlations.Received(1).TryMarkSettledAsync(
                end.SubFlowInstanceId, SubItemTerminalOutcome.Completed, Now, Arg.Any<CancellationToken>());
        }
    }

    private Task VerifyNothingSettledAsync() =>
        _correlations.DidNotReceive().TryMarkSettledAsync(
            Arg.Any<Guid>(), Arg.Any<SubItemTerminalOutcome>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
}
