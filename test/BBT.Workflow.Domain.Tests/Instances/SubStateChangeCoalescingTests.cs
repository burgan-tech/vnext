using System;
using System.Linq;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances.Events;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Instances;

/// <summary>
/// <c>sub:state-changed</c> is coalesced to one event per activation episode.
/// <para>
/// <see cref="Instance.ChangeState"/> only ARMS the notification; the pipeline publishes it at the
/// episode's rest point via <see cref="Instance.PublishPendingSubStateChange"/>. An auto-chain
/// crossing A→B→C→D is one episode with one observable outcome — D — and the parent can act on
/// nothing in between, because the chain has not stopped. Publishing per hop made this the
/// runtime's highest-volume signal and moved the parent's state-function ETag on every hop.
/// </para>
/// <para>
/// The value the parent ends up with is unchanged: the LAST event of the old per-hop burst carried
/// the same <c>NewState</c> the single coalesced event carries now.
/// </para>
/// </summary>
public class SubStateChangeCoalescingTests : DomainTestBase<DomainEntryPoint>
{
    private static Instance CreateSubFlow()
    {
        var instance = InstanceFactory.CreateDefault();
        instance.ExtraProperties[DomainConsts.MetaDataKeys.FlowType] = WorkflowType.SubFlow.Code;
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Id] = Guid.NewGuid().ToString();
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Domain] = "parent-domain";
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Flow] = "parent-flow";
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Version] = "1.0.0";
        instance.ClearDomainEvents();
        return instance;
    }

    private static State S(string key) => StateFactory.CreateDefault(key, StateType.Intermediate);

    private static InstanceSubStateChangedEvent[] SubStateEvents(Instance instance) =>
        instance.GetDomainEvents().Select(e => e.Event)
            .OfType<InstanceSubStateChangedEvent>()
            .ToArray();

    [Fact]
    public void ChangeState_AloneEmitsNothing()
    {
        var instance = CreateSubFlow();

        instance.ChangeState(S("b"));

        SubStateEvents(instance).ShouldBeEmpty();
    }

    /// <summary>
    /// The heart of it: three hops, one event, carrying the FINAL state — byte-for-byte the
    /// <c>NewState</c> the old burst's last event carried.
    /// </summary>
    [Fact]
    public void AnAutoChain_CollapsesToOneEventCarryingTheFinalState()
    {
        var instance = CreateSubFlow();
        var start = instance.GetCurrentState;

        instance.ChangeState(S("b"));
        instance.ChangeState(S("c"));
        instance.ChangeState(S("d"));
        instance.PublishPendingSubStateChange();

        var published = SubStateEvents(instance).ShouldHaveSingleItem();
        published.NewState.ShouldBe("d");
        published.PreviousState.ShouldBe(start);
    }

    [Fact]
    public void PublishingTwice_EmitsOnce()
    {
        var instance = CreateSubFlow();
        instance.ChangeState(S("b"));

        instance.PublishPendingSubStateChange();
        instance.PublishPendingSubStateChange();

        SubStateEvents(instance).Length.ShouldBe(1);
    }

    [Fact]
    public void ARestPointWithNoStateChange_EmitsNothing()
    {
        var instance = CreateSubFlow();

        instance.PublishPendingSubStateChange();

        SubStateEvents(instance).ShouldBeEmpty();
    }

    /// <summary>
    /// A <c>$self</c> transition is not a state change, and never was: the same-state guard in
    /// <c>ChangeState</c> predates the coalescing and still holds. Worth pinning, because a
    /// frequently invoked <c>$self</c> shared transition would otherwise notify the parent on every
    /// call for a state that never moved.
    /// </summary>
    [Fact]
    public void ASelfTransition_EmitsNothing()
    {
        var instance = CreateSubFlow();
        instance.ChangeState(S("b"));
        instance.PublishPendingSubStateChange();
        instance.ClearDomainEvents();

        instance.ChangeState(S("b"));
        instance.PublishPendingSubStateChange();

        SubStateEvents(instance).ShouldBeEmpty();
    }

    /// <summary>
    /// A chain that wanders and returns is, from the parent's point of view, a chain that did
    /// nothing — and nothing was published in between to correct.
    /// </summary>
    [Fact]
    public void AChainReturningToItsStartingState_EmitsNothing()
    {
        var instance = CreateSubFlow();
        instance.ChangeState(S("a"));
        instance.PublishPendingSubStateChange();
        instance.ClearDomainEvents();

        instance.ChangeState(S("b"));
        instance.ChangeState(S("a"));
        instance.PublishPendingSubStateChange();

        SubStateEvents(instance).ShouldBeEmpty();
    }

    [Fact]
    public void ARootInstance_NeverEmits()
    {
        var instance = InstanceFactory.CreateDefault();
        instance.ClearDomainEvents();

        instance.ChangeState(S("b"));
        instance.PublishPendingSubStateChange();

        SubStateEvents(instance).ShouldBeEmpty();
    }

    /// <summary>
    /// Each episode reports its own move. The second episode's <c>PreviousState</c> is where the
    /// first one left off, so the chain of events remains gap-free.
    /// </summary>
    [Fact]
    public void ASecondEpisode_ReportsItsOwnMove()
    {
        var instance = CreateSubFlow();
        instance.ChangeState(S("b"));
        instance.PublishPendingSubStateChange();
        instance.ClearDomainEvents();

        instance.ChangeState(S("c"));
        instance.PublishPendingSubStateChange();

        var published = SubStateEvents(instance).ShouldHaveSingleItem();
        published.PreviousState.ShouldBe("b");
        published.NewState.ShouldBe("c");
    }

    // ─── the status half of the trigger (Edge B) ─────────────────────────────

    /// <summary>
    /// The hole a state-only trigger leaves. An episode can come to rest in the state it started
    /// in — a <c>$self</c> shared transition, a retry landing back in the same state — and the
    /// accept stamped every ancestor Busy on the way down. With nothing published, those ancestors
    /// stay Busy and a client long-polling one of them waits on a chain that has already finished.
    /// Nothing later moves them, which is why this case, unlike a dropped state change, does not
    /// heal itself.
    /// </summary>
    [Fact]
    public void AnEpisodeThatOnlyChangedStatus_StillReportsToTheParent()
    {
        var instance = CreateSubFlow();

        var published = instance.PublishPendingSubStateChange(statusChanged: true);

        published.ShouldBeTrue();
        var evt = SubStateEvents(instance).ShouldHaveSingleItem();
        evt.NewState.ShouldBe(instance.GetCurrentState);
        evt.PreviousState.ShouldBe(instance.GetCurrentState);
        evt.NewStatus.ShouldBe(InstanceStatus.Active.Code);
    }

    [Fact]
    public void AnEpisodeThatMovedNothing_StillPublishesNothing()
    {
        var instance = CreateSubFlow();

        instance.PublishPendingSubStateChange().ShouldBeFalse();

        SubStateEvents(instance).ShouldBeEmpty();
    }

    /// <summary>
    /// A state change and a status change in the same episode are still ONE event — the coalescing
    /// contract is unchanged, the status only adds a reason to publish, never a second publish.
    /// </summary>
    [Fact]
    public void AStateAndStatusChangeInOneEpisode_RemainOneEvent()
    {
        var instance = CreateSubFlow();

        instance.ChangeState(S("b"));
        instance.ChangeState(S("c"));
        instance.PublishPendingSubStateChange(statusChanged: true);

        var evt = SubStateEvents(instance).ShouldHaveSingleItem();
        evt.NewState.ShouldBe("c");
    }

    /// <summary>
    /// The ordering authority. A wall clock cannot order two notifications produced on different
    /// pods; a counter incremented inside the publishing transaction can.
    /// </summary>
    [Fact]
    public void EveryNotification_CarriesAStrictlyIncreasingSequence()
    {
        var instance = CreateSubFlow();

        instance.ChangeState(S("b"));
        instance.PublishPendingSubStateChange();
        instance.ChangeState(S("c"));
        instance.PublishPendingSubStateChange();

        var sequences = SubStateEvents(instance).Select(e => e.NotificationSeq).ToArray();
        sequences.ShouldBe([1L, 2L]);
    }

    // ─── terminal Completed rest points: the terminal event owns them ────────

    private static State Finish(string key = "done") => StateFactory.CreateDefault(key, StateType.Finish, StateSubType.Success);

    private static T[] EventsOf<T>(Instance instance) =>
        instance.GetDomainEvents().Select(e => e.Event).OfType<T>().ToArray();

    /// <summary>
    /// A finish state: <c>HandleFinishStep</c> calls <see cref="Instance.Complete"/> before the
    /// settlement flushes the episode. The notification would carry the child's terminal Completed
    /// status, which no receiver ever applied; only <c>sub:completed</c> is raised.
    /// </summary>
    [Fact]
    public void AFinishStateRestPoint_RaisesNoSubStateEvent_ButStillTheCompletionEvent()
    {
        var instance = CreateSubFlow();
        instance.ChangeState(S("b"));
        instance.PublishPendingSubStateChange();
        instance.ClearDomainEvents();

        instance.ChangeState(Finish());
        instance.Complete("child-domain");

        instance.PublishPendingSubStateChange().ShouldBeFalse();

        SubStateEvents(instance).ShouldBeEmpty();
        EventsOf<InstanceSubCompletedEvent>(instance).ShouldHaveSingleItem().CompletedState.ShouldBe("done");
        instance.SubStateNotificationSeq.ShouldBe(1L);
    }

    /// <summary>
    /// <c>exit</c> ends in a finish state through <see cref="Instance.Complete"/> as well — the same
    /// rest point as a finish state, reached from the well-known transition. Pinned separately so the
    /// exit path stays covered even if the two diverge.
    /// </summary>
    [Fact]
    public void AnExitRestPoint_RaisesNoSubStateEvent_ButStillTheCompletionEvent()
    {
        var instance = CreateSubFlow();
        instance.Busy();
        instance.ClearDomainEvents();

        instance.ChangeState(Finish("exited"));
        instance.Complete("child-domain", sync: true);

        instance.PublishPendingSubStateChange(statusChanged: true).ShouldBeFalse();

        SubStateEvents(instance).ShouldBeEmpty();
        EventsOf<InstanceSubCompletedEvent>(instance).ShouldHaveSingleItem().CompletedState.ShouldBe("exited");
    }

    /// <summary>A cancel writes Completed too; only <c>sub:canceled</c> is raised.</summary>
    [Fact]
    public void ACancelRestPoint_RaisesNoSubStateEvent_ButStillTheCancelEvent()
    {
        var instance = CreateSubFlow();
        instance.ChangeState(S("b"));
        instance.PublishPendingSubStateChange();
        instance.ClearDomainEvents();

        instance.ChangeState(StateFactory.CreateDefault("canceled", StateType.Finish, StateSubType.Cancelled));
        instance.Cancel("child-domain");

        instance.PublishPendingSubStateChange(statusChanged: true).ShouldBeFalse();

        SubStateEvents(instance).ShouldBeEmpty();
        EventsOf<InstanceSubCanceledEvent>(instance).ShouldHaveSingleItem().CanceledState.ShouldBe("canceled");
        instance.SubStateNotificationSeq.ShouldBe(1L);
    }

    /// <summary>
    /// A child whose start transition lands directly in a finish state. Its creation flush still
    /// publishes the initial state (the parent's first notification, sequence 1); the start hop's
    /// rest point publishes nothing more, and the counter stays at 1.
    /// </summary>
    [Fact]
    public void AStartTransitionIntoAFinishState_PublishesOnlyTheCreationNotification()
    {
        var instance = CreateSubFlow();
        var initial = StateFactory.CreateDefault("start", StateType.Initial);

        // InstanceCommandAppService.CreateAndPrepareInstanceAsync
        instance.ChangeState(initial);
        instance.PublishPendingSubStateChange().ShouldBeTrue();
        instance.Busy();

        // The start hop: ChangeStateStep → HandleFinishStep → TransitionSettlement.
        instance.ChangeState(Finish());
        instance.Complete("child-domain");
        instance.PublishPendingSubStateChange(statusChanged: true).ShouldBeFalse();

        var only = SubStateEvents(instance).ShouldHaveSingleItem();
        only.NewState.ShouldBe("start");
        only.NewStatus.ShouldBe(InstanceStatus.Active.Code);
        only.NotificationSeq.ShouldBe(1L);
        instance.SubStateNotificationSeq.ShouldBe(1L);
        EventsOf<InstanceSubCompletedEvent>(instance).ShouldHaveSingleItem();
    }

    /// <summary>
    /// Non-terminal rest points are unchanged: one event per episode, carrying the status at rest.
    /// </summary>
    [Fact]
    public void ANonTerminalRestPoint_StillPublishesExactlyOnce()
    {
        var instance = CreateSubFlow();
        instance.Busy();

        instance.ChangeState(S("b"));
        instance.ChangeState(StateFactory.CreateDefault("hold", StateType.Intermediate, StateSubType.Busy));
        instance.PublishPendingSubStateChange().ShouldBeTrue();
        instance.PublishPendingSubStateChange(statusChanged: true).ShouldBeTrue();

        var events = SubStateEvents(instance);
        events.Length.ShouldBe(2);
        events[0].NewState.ShouldBe("hold");
        events[0].NewStatus.ShouldBe(InstanceStatus.Busy.Code);
        events.Select(e => e.NotificationSeq).ShouldBe([1L, 2L]);
    }

    /// <summary>A SubProcess child never published this notification, terminal or not.</summary>
    [Fact]
    public void ASubProcessChild_NeverPublishes()
    {
        var instance = CreateSubFlow();
        instance.ExtraProperties[DomainConsts.MetaDataKeys.FlowType] = WorkflowType.SubProcess.Code;

        instance.ChangeState(S("b"));
        instance.PublishPendingSubStateChange(statusChanged: true).ShouldBeFalse();
        instance.ChangeState(Finish());
        instance.Complete("child-domain");
        instance.PublishPendingSubStateChange(statusChanged: true).ShouldBeFalse();

        SubStateEvents(instance).ShouldBeEmpty();
        EventsOf<InstanceSubCompletedEvent>(instance).ShouldHaveSingleItem();
    }
}
