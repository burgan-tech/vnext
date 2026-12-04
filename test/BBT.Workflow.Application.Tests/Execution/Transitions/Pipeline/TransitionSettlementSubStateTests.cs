using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Workflow.BackgroundJobs;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Instances;
using BBT.Workflow.Instances.Events;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.Execution.Transitions.Pipeline;

/// <summary>
/// The episode's <c>sub:state-changed</c> as the pipeline stages it: <see cref="TransitionSettlement"/>
/// publishes it at a non-terminal rest point, and raises none at a terminal Completed one (finish
/// state, cancel, exit), where <c>HandleFinishStep</c> already deferred the terminal event that
/// carries the transition to the parent.
/// </summary>
public sealed class TransitionSettlementSubStateTests
{
    private const string Domain = "child-domain";
    private const string WorkflowKey = "child-flow";
    private const string WorkflowVersion = "1.0.0";

    [Fact]
    public async Task FinishRestPoint_DefersTheCompletionEvent_AndNoSubStateEvent()
    {
        var finish = State.Create("done", StateType.Finish, StateSubType.Success, VersionStrategy.IncreaseMinor.Code);
        var context = CreateContext(BusySubFlow(), finish);

        // ChangeStateStep → HandleFinishStep, each draining the aggregate into the directives.
        context.Instance.ChangeState(finish);
        context.ExtractAndDeferInstanceEvents();
        context.Instance.Complete(Domain);
        context.ExtractAndDeferInstanceEvents();

        await Settle(context, resolvedStatus: null);

        var deferred = context.Directives.ConsumeDeferredEvents().Select(e => e.Event).ToArray();
        deferred.OfType<InstanceSubCompletedEvent>().ShouldHaveSingleItem();
        deferred.OfType<InstanceSubStateChangedEvent>().ShouldBeEmpty();
        context.Instance.GetDomainEvents().ShouldBeEmpty();
        context.Instance.SubStateNotificationSeq.ShouldBe(0L);
    }

    [Fact]
    public async Task CancelRestPoint_DefersTheCancelEvent_AndNoSubStateEvent()
    {
        var canceled = State.Create("canceled", StateType.Finish, StateSubType.Cancelled, VersionStrategy.IncreaseMinor.Code);
        var cancel = Transition.Create(
            WellKnownTransitionKeys.Cancel, null, "canceled", TriggerType.Manual, VersionStrategy.IncreaseMinor.Code);
        var context = CreateContext(BusySubFlow(), canceled, cancel);

        context.Instance.ChangeState(canceled);
        context.ExtractAndDeferInstanceEvents();
        context.Instance.Cancel(Domain);
        context.ExtractAndDeferInstanceEvents();

        await Settle(context, resolvedStatus: null);

        var deferred = context.Directives.ConsumeDeferredEvents().Select(e => e.Event).ToArray();
        deferred.OfType<InstanceSubCanceledEvent>().ShouldHaveSingleItem();
        deferred.OfType<InstanceSubStateChangedEvent>().ShouldBeEmpty();
    }

    [Fact]
    public async Task NonTerminalRestPoint_StillDefersExactlyOneSubStateEvent()
    {
        var waiting = State.Create("waiting", StateType.Intermediate, StateSubType.None, VersionStrategy.IncreaseMinor.Code);
        var context = CreateContext(BusySubFlow(), waiting);
        var repository = Substitute.For<IInstanceRepository>();
        repository.TryReleaseBusyAsync(context.Instance, Arg.Any<CancellationToken>()).Returns(true);

        context.Instance.ChangeState(waiting);
        context.ExtractAndDeferInstanceEvents();

        await Settle(context, InstanceStatus.Active, repository);

        var evt = context.Directives.ConsumeDeferredEvents().Select(e => e.Event)
            .OfType<InstanceSubStateChangedEvent>().ShouldHaveSingleItem();
        evt.NewState.ShouldBe("waiting");
        evt.NotificationSeq.ShouldBe(1L);
    }

    private static Task Settle(
        TransitionExecutionContext context,
        InstanceStatus? resolvedStatus,
        IInstanceRepository? repository = null)
        => TransitionSettlement.ApplyAsync(
            context,
            resolvedStatus,
            scheduleNotification: false,
            repository ?? Substitute.For<IInstanceRepository>(),
            Substitute.For<IStateNotificationScheduler>(),
            NullLogger.Instance,
            CancellationToken.None,
            chainSettled: true);

    private static Instance BusySubFlow()
    {
        var instance = Instance.Create(Guid.NewGuid(), WorkflowKey, WorkflowVersion, "child");
        instance.ExtraProperties[DomainConsts.MetaDataKeys.FlowType] = WorkflowType.SubFlow.Code;
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Id] = Guid.NewGuid().ToString();
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Domain] = "parent-domain";
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Flow] = "parent-flow";
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Version] = "1.0.0";
        instance.Busy();
        instance.ClearDomainEvents();
        return instance;
    }

    private static TransitionExecutionContext CreateContext(Instance instance, State target, Transition? transition = null)
    {
        var current = State.Create("running", StateType.Intermediate, StateSubType.None, VersionStrategy.IncreaseMinor.Code);
        var workflow = Definitions.Workflow.Create();
        workflow.SetReference(new Reference(WorkflowKey, Domain, "sys-flows", WorkflowVersion));
        workflow.AddState(current);
        workflow.AddState(target);

        return new TransitionExecutionContext
        {
            Domain = Domain,
            WorkflowKey = WorkflowKey,
            InstanceId = instance.Id,
            TransitionKey = transition?.Key ?? "go",
            Transition = transition,
            Workflow = workflow,
            Instance = instance,
            Current = current,
            Target = target,
            OwnsStatus = true
        };
    }
}
