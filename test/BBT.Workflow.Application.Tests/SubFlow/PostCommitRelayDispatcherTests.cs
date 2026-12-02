using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Events;
using BBT.Aether.Results;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Application.Tests.Telemetry;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution.PostCommit.Relay;
using BBT.Workflow.Gateway;
using BBT.Workflow.Instances.Events;
using BBT.Workflow.Logging;
using BBT.Workflow.Runtime;
using BBT.Workflow.SubFlow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.SubFlow;

/// <summary>
/// Pins <see cref="PostCommitRelayDispatcher"/> and the relays registered on it: an event whose
/// runtime type has a registered <see cref="IPostCommitEventRelay{TEvent}"/> is delivered to its
/// receiver immediately through <see cref="IInstanceCommandGateway"/>; one without a registration is
/// skipped and travels the outbox alone. Every failure is swallowed and logged, because the
/// originating commit already stands and the event's outbox row guarantees the Inbox backup.
/// </summary>
public sealed class PostCommitRelayDispatcherTests : IDisposable
{
    // xUnit builds one instance per test, so this collects only the running test's trace.
    private readonly TraceSpanCollector _spans = new("BBT.Workflow.Pipeline");

    public void Dispose()
    {
        _spans.Dispose();
        Activity.Current = null;
    }

    private static DomainEventEnvelope Envelope(IDistributedEvent evt) =>
        new(evt, new EventMetadata(evt.GetType(), "test.event", 1, "pubsub", "topic", "source"));

    /// <summary>A runtime that hosts no parent domain: every relay target is remote.</summary>
    private static IRuntimeInfoProvider RemoteRuntime()
    {
        var runtime = Substitute.For<IRuntimeInfoProvider>();
        runtime.IsDomainMatch(Arg.Any<string?>()).Returns(false);
        return runtime;
    }

    private static IRuntimeInfoProvider MatchingRuntime()
    {
        var runtime = Substitute.For<IRuntimeInfoProvider>();
        runtime.IsDomainMatch(Arg.Any<string?>()).Returns(true);
        return runtime;
    }

    /// <summary>
    /// The production registrations, mirroring <c>AddPipelineServices</c>. Registration IS the
    /// opt-in, so the set built here is exactly what decides which events relay.
    /// </summary>
    private static ServiceProvider Registrations(
        IInstanceCommandGateway gateway,
        Action<IServiceCollection>? extra = null,
        IRuntimeInfoProvider? runtime = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(gateway);
        // Production registers ONE provider: the relays and the dispatcher read the same one.
        services.AddSingleton(runtime ?? MatchingRuntime());
        services.AddScoped<IPostCommitEventRelay<InstanceSubCompletedEvent>, InstanceSubCompletedRelay>();
        services.AddScoped<IPostCommitEventRelay<InstanceSubFaultedEvent>, InstanceSubFaultedRelay>();
        services.AddScoped<IPostCommitEventRelay<InstanceSubCanceledEvent>, InstanceSubCanceledRelay>();
        services.AddScoped<IPostCommitEventRelay<InstanceSubStateChangedEvent>, InstanceSubStateChangedRelay>();
        extra?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static PostCommitRelayDispatcher Dispatcher(
        IServiceProvider provider, IRuntimeInfoProvider runtime, ILogger<PostCommitRelayDispatcher>? logger = null) =>
        new(provider, runtime, logger ?? NullLogger<PostCommitRelayDispatcher>.Instance);

    private static InstanceSubCompletedEvent CompletedEvent(bool sync = false, Dictionary<string, string?>? carriedHeaders = null) => new()
    {
        InstanceId = Guid.NewGuid(),
        Domain = "orders",
        Flow = "order-flow",
        Version = "1.0.0",
        SubInstanceId = Guid.NewGuid(),
        CompletedState = "done",
        CompletedAt = DateTime.UtcNow,
        Sync = sync,
        CarriedHeaders = carriedHeaders
    };

    private static InstanceSubStateChangedEvent StateChangedEvent() => new()
    {
        ParentInstanceId = Guid.NewGuid(),
        SubInstanceId = Guid.NewGuid(),
        Domain = "orders",
        Flow = "order-flow",
        Version = "1.0.0",
        NewState = "running",
        PreviousState = "start",
        NewStateType = 2,
        NewStateSubType = 0,
        ChangedAt = DateTime.UtcNow
    };

    [Fact]
    public async Task Relays_SubCompleted_Through_Gateway_Complete()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        gateway.CompleteAsync(Arg.Any<FlowCompletedInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Ok());
        var sut = Dispatcher(Registrations(gateway), MatchingRuntime());

        var evt = CompletedEvent(sync: true);
        await sut.RelayAsync([Envelope(evt)], CancellationToken.None);

        await gateway.Received(1).CompleteAsync(
            Arg.Is<FlowCompletedInput>(i => i.Sync && i.SubInstanceId == evt.SubInstanceId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Relays_SubFaulted_And_SubCanceled_To_Their_Gateway_Methods()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        gateway.FaultAsync(Arg.Any<SubFlowFaultedInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Ok());
        gateway.CancelAsync(Arg.Any<SubItemCanceledInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Ok());
        // A fault is relayed only to a parent hosted in another domain (vnext#1256).
        var runtime = RemoteRuntime();
        var sut = Dispatcher(Registrations(gateway, runtime: runtime), runtime);

        var faulted = new InstanceSubFaultedEvent
        {
            InstanceId = Guid.NewGuid(),
            Domain = "orders",
            Flow = "order-flow",
            Version = "1.0.0",
            SubInstanceId = Guid.NewGuid(),
            FaultedState = "error",
            FaultedAt = DateTime.UtcNow
        };
        var canceled = new InstanceSubCanceledEvent
        {
            InstanceId = Guid.NewGuid(),
            Domain = "orders",
            Flow = "order-flow",
            Version = "1.0.0",
            SubInstanceId = Guid.NewGuid(),
            CanceledState = "canceled",
            CanceledAt = DateTime.UtcNow,
            SubItemType = SubItemType.SubFlow,
            TerminationOrigin = TerminationOrigin.Direct,
            InitiatorInstanceId = Guid.NewGuid(),
            CascadeId = Guid.NewGuid()
        };

        await sut.RelayAsync([Envelope(faulted), Envelope(canceled)], CancellationToken.None);

        await gateway.Received(1).FaultAsync(
            Arg.Is<SubFlowFaultedInput>(i => i.SubInstanceId == faulted.SubInstanceId),
            Arg.Any<CancellationToken>());
        await gateway.Received(1).CancelAsync(
            Arg.Is<SubItemCanceledInput>(i => i.SubInstanceId == canceled.SubInstanceId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Relays_Carry_CarriedHeaders_Verbatim()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        gateway.CompleteAsync(Arg.Any<FlowCompletedInput>(), Arg.Any<CancellationToken>()).Returns(Result.Ok());
        gateway.FaultAsync(Arg.Any<SubFlowFaultedInput>(), Arg.Any<CancellationToken>()).Returns(Result.Ok());
        gateway.CancelAsync(Arg.Any<SubItemCanceledInput>(), Arg.Any<CancellationToken>()).Returns(Result.Ok());
        // Remote parents: a fault to a hosted parent is skipped (vnext#1256).
        var runtime = RemoteRuntime();
        var sut = Dispatcher(Registrations(gateway, runtime: runtime), runtime);

        var headers = new Dictionary<string, string?> { ["x-a"] = "1", ["x-b"] = null };
        var completed = CompletedEvent(carriedHeaders: headers);
        var faulted = new InstanceSubFaultedEvent
        {
            InstanceId = Guid.NewGuid(), Domain = "orders", Flow = "order-flow", Version = "1.0.0",
            SubInstanceId = Guid.NewGuid(), FaultedState = "error", FaultedAt = DateTime.UtcNow,
            CarriedHeaders = headers
        };
        var canceled = new InstanceSubCanceledEvent
        {
            InstanceId = Guid.NewGuid(), Domain = "orders", Flow = "order-flow", Version = "1.0.0",
            SubInstanceId = Guid.NewGuid(), CanceledState = "canceled", CanceledAt = DateTime.UtcNow,
            SubItemType = SubItemType.SubFlow, TerminationOrigin = TerminationOrigin.Direct,
            InitiatorInstanceId = Guid.NewGuid(), CascadeId = Guid.NewGuid(),
            CarriedHeaders = headers
        };
        var completedNull = CompletedEvent();

        await sut.RelayAsync([Envelope(completed), Envelope(faulted), Envelope(canceled), Envelope(completedNull)],
            CancellationToken.None);

        await gateway.Received(1).CompleteAsync(
            Arg.Is<FlowCompletedInput>(i => i.SubInstanceId == completed.SubInstanceId
                && i.CarriedHeaders != null && i.CarriedHeaders.Count == 2
                && i.CarriedHeaders["x-a"] == "1" && i.CarriedHeaders["x-b"] == null),
            Arg.Any<CancellationToken>());
        await gateway.Received(1).FaultAsync(
            Arg.Is<SubFlowFaultedInput>(i => i.CarriedHeaders != null && i.CarriedHeaders["x-a"] == "1"),
            Arg.Any<CancellationToken>());
        await gateway.Received(1).CancelAsync(
            Arg.Is<SubItemCanceledInput>(i => i.CarriedHeaders != null && i.CarriedHeaders["x-a"] == "1"),
            Arg.Any<CancellationToken>());
        await gateway.Received(1).CompleteAsync(
            Arg.Is<FlowCompletedInput>(i => i.SubInstanceId == completedNull.SubInstanceId && i.CarriedHeaders == null),
            Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// The inverse of what the terminal-only relay pinned before this change: the sub-state event is
    /// now a registered, relayed event rather than one the dispatcher steps over.
    /// </summary>
    [Fact]
    public async Task Relays_SubStateChanged_Through_Gateway_UpdateSubFlowState()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        gateway.UpdateSubFlowStateAsync(Arg.Any<SubFlowStateChangedInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Ok());
        var sut = Dispatcher(Registrations(gateway), MatchingRuntime());

        var evt = StateChangedEvent();
        await sut.RelayAsync([Envelope(evt)], CancellationToken.None);

        await gateway.Received(1).UpdateSubFlowStateAsync(
            Arg.Is<SubFlowStateChangedInput>(i =>
                i.SubInstanceId == evt.SubInstanceId
                && i.ParentInstanceId == evt.ParentInstanceId
                && i.NewState == evt.NewState
                && i.ChangedAt == evt.ChangedAt),
            Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A child's terminal Completed status is not relayed: the terminal event raised in the same
    /// commit is relayed just before it and owns that transition. The span still reports the skip.
    /// </summary>
    [Fact]
    public async Task Does_Not_Relay_A_SubStateChanged_Reporting_Terminal_Completed()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        var sut = Dispatcher(Registrations(gateway), MatchingRuntime());

        var evt = new InstanceSubStateChangedEvent
        {
            ParentInstanceId = Guid.NewGuid(),
            SubInstanceId = Guid.NewGuid(),
            Domain = "orders",
            Flow = "order-flow",
            Version = "1.0.0",
            NewState = "done",
            PreviousState = "running",
            NewStateType = 3,
            NewStateSubType = 1,
            ChangedAt = DateTime.UtcNow,
            NewStatus = "C"
        };
        await sut.RelayAsync([Envelope(evt)], CancellationToken.None);

        gateway.ReceivedCalls().ShouldBeEmpty();
        var span = _spans.Spans.Single(a => a.DisplayName == "PostCommit.EventRelay");
        span.GetTagItem(TelemetryConstants.TagNames.RelayOutcome).ShouldBe(PostCommitRelayOutcomes.Skipped);
    }

    [Fact]
    public async Task Skips_Events_With_No_Registered_Relay()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        var sut = Dispatcher(Registrations(gateway), MatchingRuntime());

        await sut.RelayAsync([Envelope(new UnregisteredEvent())], CancellationToken.None);

        gateway.ReceivedCalls().ShouldBeEmpty();
    }

    /// <summary>
    /// The extensibility contract from the council decision: opting a new event into the relay path
    /// is one relay class plus one registration — no edit to the dispatcher, and no marker on the
    /// event contract.
    /// </summary>
    [Fact]
    public async Task Registering_A_Relay_For_A_New_Event_Type_Needs_No_Dispatcher_Change()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        var relay = new RecordingRelay();
        var provider = Registrations(gateway, s => s.AddSingleton<IPostCommitEventRelay<UnregisteredEvent>>(relay));
        var sut = Dispatcher(provider, MatchingRuntime());

        await sut.RelayAsync([Envelope(new UnregisteredEvent())], CancellationToken.None);

        relay.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task Gateway_Failure_Is_Swallowed_And_Logged()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        gateway.CompleteAsync(Arg.Any<FlowCompletedInput>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result>>(_ => throw new InvalidOperationException("boom"));
        var sut = Dispatcher(Registrations(gateway), MatchingRuntime());

        await Should.NotThrowAsync(() => sut.RelayAsync([Envelope(CompletedEvent())], CancellationToken.None));

        _spans.Spans.Single(a => a.DisplayName == "PostCommit.EventRelay")
            .GetTagItem(TelemetryConstants.TagNames.RelayOutcome)
            .ShouldBe(PostCommitRelayOutcomes.Failed);
    }

    [Fact]
    public async Task Gateway_ResultFail_Is_Swallowed_And_Logged()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        gateway.CompleteAsync(Arg.Any<FlowCompletedInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(Error.Failure("test.failure", "nope")));
        var sut = Dispatcher(Registrations(gateway), MatchingRuntime());

        await Should.NotThrowAsync(() => sut.RelayAsync([Envelope(CompletedEvent())], CancellationToken.None));

        await gateway.Received(1).CompleteAsync(Arg.Any<FlowCompletedInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Tags_RelayRoute_Local_And_Remote()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        gateway.CompleteAsync(Arg.Any<FlowCompletedInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Ok());

        var localRuntime = Substitute.For<IRuntimeInfoProvider>();
        localRuntime.IsDomainMatch("orders").Returns(true);
        await Dispatcher(Registrations(gateway), localRuntime)
            .RelayAsync([Envelope(CompletedEvent())], CancellationToken.None);

        var remoteRuntime = Substitute.For<IRuntimeInfoProvider>();
        remoteRuntime.IsDomainMatch("orders").Returns(false);
        await Dispatcher(Registrations(gateway), remoteRuntime)
            .RelayAsync([Envelope(CompletedEvent())], CancellationToken.None);

        var spans = _spans.Spans.Where(a => a.DisplayName == "PostCommit.EventRelay").ToList();
        spans.Count.ShouldBe(2);
        spans[0].GetTagItem(TelemetryConstants.TagNames.RelayRoute).ShouldBe("local");
        spans[1].GetTagItem(TelemetryConstants.TagNames.RelayRoute).ShouldBe("remote");
        spans.ShouldAllBe(s => Equals(s.GetTagItem(TelemetryConstants.TagNames.DeliveryRole), "relay"));
    }

    /// <summary>
    /// The cross-domain bound belongs to the relay, not the dispatcher: a terminal relay declares no
    /// timeout and keeps its historical unbounded behaviour, while the sub-state relay's own bound
    /// releases the hop and reports <c>timeout</c>.
    /// </summary>
    [Fact]
    public async Task Remote_Leg_That_Outruns_The_Relays_Bound_Reports_Timeout()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        gateway.UpdateSubFlowStateAsync(Arg.Any<SubFlowStateChangedInput>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                return Result.Ok();
            });

        var remoteRuntime = Substitute.For<IRuntimeInfoProvider>();
        remoteRuntime.IsDomainMatch("orders").Returns(false);

        var provider = Registrations(gateway, s =>
        {
            s.RemoveAll<IPostCommitEventRelay<InstanceSubStateChangedEvent>>();
            s.AddSingleton<IPostCommitEventRelay<InstanceSubStateChangedEvent>>(
                new ShortTimeoutStateRelay(gateway));
        });

        await Should.NotThrowAsync(() => Dispatcher(provider, remoteRuntime)
            .RelayAsync([Envelope(StateChangedEvent())], CancellationToken.None));

        _spans.Spans.Single(a => a.DisplayName == "PostCommit.EventRelay")
            .GetTagItem(TelemetryConstants.TagNames.RelayOutcome)
            .ShouldBe(PostCommitRelayOutcomes.Timeout);
    }

    /// <summary>
    /// vnext#1256: a fault is relayed only to a parent hosted in ANOTHER domain, whose fault the child
    /// domain's Inbox drops. A parent hosted here keeps its Inbox delivery: relaying it in-process
    /// would run the parent's error-boundary chain inside the child's request, on the child's budget.
    /// </summary>
    [Fact]
    public async Task SubFaulted_To_A_Parent_Hosted_Here_Is_Skipped_And_Left_To_The_Inbox()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        var runtime = MatchingRuntime();
        var sut = Dispatcher(Registrations(gateway, runtime: runtime), runtime);

        await sut.RelayAsync([Envelope(FaultedEvent())], CancellationToken.None);

        await gateway.DidNotReceiveWithAnyArgs().FaultAsync(default!, default);
        var span = _spans.Spans.Single(a => a.DisplayName == "PostCommit.EventRelay");
        span.GetTagItem(TelemetryConstants.TagNames.RelayOutcome).ShouldBe(PostCommitRelayOutcomes.Skipped);
        span.GetTagItem(TelemetryConstants.TagNames.RelayRoute).ShouldBe("local");
    }

    [Fact]
    public async Task SubFaulted_To_A_Parent_In_Another_Domain_Is_Relayed()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        gateway.FaultAsync(Arg.Any<SubFlowFaultedInput>(), Arg.Any<CancellationToken>()).Returns(Result.Ok());
        var runtime = RemoteRuntime();
        var sut = Dispatcher(Registrations(gateway, runtime: runtime), runtime);
        var evt = FaultedEvent();

        await sut.RelayAsync([Envelope(evt)], CancellationToken.None);

        await gateway.Received(1).FaultAsync(
            Arg.Is<SubFlowFaultedInput>(i => i.SubInstanceId == evt.SubInstanceId && i.InstanceId == evt.InstanceId),
            Arg.Any<CancellationToken>());
        _spans.Spans.Single(a => a.DisplayName == "PostCommit.EventRelay")
            .GetTagItem(TelemetryConstants.TagNames.RelayOutcome).ShouldBe(PostCommitRelayOutcomes.Relayed);
    }

    /// <summary>The skip is the fault relay's own decision: completion and cancel still relay to a hosted parent.</summary>
    [Fact]
    public async Task The_Hosted_Parent_Skip_Applies_To_Faults_Only()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        gateway.CompleteAsync(Arg.Any<FlowCompletedInput>(), Arg.Any<CancellationToken>()).Returns(Result.Ok());
        var runtime = MatchingRuntime();
        var sut = Dispatcher(Registrations(gateway, runtime: runtime), runtime);

        await sut.RelayAsync([Envelope(CompletedEvent())], CancellationToken.None);

        await gateway.Received(1).CompleteAsync(Arg.Any<FlowCompletedInput>(), Arg.Any<CancellationToken>());
    }

    // vnext#1256 — a terminal event that could not reach a parent in another domain and has no backup
    // is the alert signal for a stuck cross-domain parent (40142, Error). The relay-failure warnings
    // carry the ids and the route. A FAULT has a backup across domains (its Inbox delivers it again
    // through the cross-domain fault backup), so its failed relay is a delay, not a loss.

    [Fact]
    public async Task A_Failed_Remote_Terminal_Relay_Without_A_Backup_Logs_The_Lost_Delivery_As_An_Error_With_Its_Ids()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        gateway.CompleteAsync(Arg.Any<FlowCompletedInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(Error.Failure("Remote:Unavailable", "parent domain unreachable")));
        var runtime = RemoteRuntime();
        var logger = new RecordingLogger();
        var evt = CompletedEvent();

        await Dispatcher(Registrations(gateway, runtime: runtime), runtime, logger)
            .RelayAsync([Envelope(evt)], CancellationToken.None);

        var rejected = logger.Entries.Single(e => e.EventId == 40126);
        rejected.Level.ShouldBe(LogLevel.Warning);
        rejected.Message.ShouldContain(evt.SubInstanceId.ToString());
        rejected.Message.ShouldContain("route remote");
        var lost = logger.Entries.Single(e => e.EventId == 40142);
        lost.Level.ShouldBe(LogLevel.Error);
        lost.Message.ShouldContain(evt.InstanceId.ToString());
        lost.Message.ShouldContain("orders");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Failed_Remote_Fault_Relay_Is_Not_A_Lost_Delivery_While_Its_Backup_Is_On(bool gatewayThrows)
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        if (gatewayThrows)
        {
            gateway.FaultAsync(Arg.Any<SubFlowFaultedInput>(), Arg.Any<CancellationToken>())
                .Returns<Task<Result>>(_ => throw new InvalidOperationException("boom"));
        }
        else
        {
            gateway.FaultAsync(Arg.Any<SubFlowFaultedInput>(), Arg.Any<CancellationToken>())
                .Returns(Result.Fail(Error.Failure("Remote:Unavailable", "parent domain unreachable")));
        }

        var runtime = RemoteRuntime();
        var logger = new RecordingLogger();

        await Dispatcher(Registrations(gateway, runtime: runtime), runtime, logger)
            .RelayAsync([Envelope(FaultedEvent())], CancellationToken.None);

        // The failure itself is still logged, with the route; only the "nothing will deliver it" alert is not.
        logger.Entries.Single(e => e.EventId is 40125 or 40126).Message.ShouldContain("route remote");
        logger.Entries.ShouldNotContain(e => e.EventId == 40142);
    }

    [Fact]
    public async Task A_Failed_Remote_Fault_Relay_Is_A_Lost_Delivery_Again_When_Its_Backup_Is_Switched_Off()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        gateway.FaultAsync(Arg.Any<SubFlowFaultedInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(Error.Failure("Remote:Unavailable", "parent domain unreachable")));
        var runtime = RemoteRuntime();
        var logger = new RecordingLogger();
        var evt = FaultedEvent();

        await Dispatcher(
                Registrations(gateway, runtime: runtime, extra: services => services.AddSingleton(
                    Options.Create(new WorkflowExecutionOptions { CrossDomainFaultBackupEnabled = false }))),
                runtime, logger)
            .RelayAsync([Envelope(evt)], CancellationToken.None);

        var lost = logger.Entries.Single(e => e.EventId == 40142);
        lost.Level.ShouldBe(LogLevel.Error);
        lost.Message.ShouldContain(evt.InstanceId.ToString());
    }

    [Fact]
    public void The_Fault_Relay_Declares_Its_Cross_Domain_Backup_Only_For_A_Parent_In_Another_Domain()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        var evt = FaultedEvent();

        // No options registered (a host without the section): the backup is on by default.
        new InstanceSubFaultedRelay(gateway, RemoteRuntime()).Describe(evt).HasCrossDomainBackup.ShouldBeTrue();
        new InstanceSubFaultedRelay(gateway, RemoteRuntime(),
                Options.Create(new WorkflowExecutionOptions { CrossDomainFaultBackupEnabled = false }))
            .Describe(evt).HasCrossDomainBackup.ShouldBeFalse();

        // A parent hosted here is skipped: its only delivery is the Inbox, no cross-domain leg exists.
        var hosted = new InstanceSubFaultedRelay(gateway, MatchingRuntime()).Describe(evt);
        hosted.SkipReason.ShouldBe(InstanceSubFaultedRelay.ParentHostedHereReason);
        hosted.HasCrossDomainBackup.ShouldBeFalse();

        // Completion and cancel have no cross-domain backup yet (vnext#1357).
        new InstanceSubCompletedRelay(gateway).Describe(CompletedEvent()).HasCrossDomainBackup.ShouldBeFalse();
    }

    [Fact]
    public async Task A_Failed_Local_Terminal_Relay_Has_A_Backup_And_Logs_No_Lost_Delivery()
    {
        var gateway = Substitute.For<IInstanceCommandGateway>();
        gateway.CompleteAsync(Arg.Any<FlowCompletedInput>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result>>(_ => throw new InvalidOperationException("boom"));
        var runtime = MatchingRuntime();
        var logger = new RecordingLogger();

        await Dispatcher(Registrations(gateway, runtime: runtime), runtime, logger)
            .RelayAsync([Envelope(CompletedEvent())], CancellationToken.None);

        logger.Entries.Single(e => e.EventId == 40125).Message.ShouldContain("route local");
        logger.Entries.ShouldNotContain(e => e.EventId == 40142);
    }

    [Fact]
    public async Task A_Failed_Remote_State_Change_Is_Not_A_Lost_Terminal_Delivery()
    {
        // The next state change corrects a missed one; only terminal events strand a parent.
        var gateway = Substitute.For<IInstanceCommandGateway>();
        gateway.UpdateSubFlowStateAsync(Arg.Any<SubFlowStateChangedInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(Error.Failure("Remote:Unavailable", "down")));
        var runtime = RemoteRuntime();
        var logger = new RecordingLogger();

        await Dispatcher(Registrations(gateway, runtime: runtime), runtime, logger)
            .RelayAsync([Envelope(StateChangedEvent())], CancellationToken.None);

        logger.Entries.ShouldContain(e => e.EventId == 40126);
        logger.Entries.ShouldNotContain(e => e.EventId == 40142);
    }

    private sealed class RecordingLogger : ILogger<PostCommitRelayDispatcher>
    {
        public List<(LogLevel Level, int EventId, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, eventId.Id, formatter(state, exception)));
    }

    private static InstanceSubFaultedEvent FaultedEvent() => new()
    {
        InstanceId = Guid.NewGuid(),
        Domain = "orders",
        Flow = "order-flow",
        Version = "1.0.0",
        SubInstanceId = Guid.NewGuid(),
        FaultedState = "error",
        FaultedAt = DateTime.UtcNow
    };

    /// <summary>An event nothing registers a relay for.</summary>
    private sealed class UnregisteredEvent : IDistributedEvent;

    private sealed class RecordingRelay : IPostCommitEventRelay<UnregisteredEvent>
    {
        public int Calls { get; private set; }

        public PostCommitRelayTarget Describe(UnregisteredEvent @event)
            => new("orders", Guid.NewGuid(), Guid.NewGuid());

        public Task<Result> RelayAsync(UnregisteredEvent @event, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(Result.Ok());
        }
    }

    /// <summary>Same shape as the production sub-state relay, with a bound short enough to test.</summary>
    private sealed class ShortTimeoutStateRelay(IInstanceCommandGateway gateway)
        : IPostCommitEventRelay<InstanceSubStateChangedEvent>
    {
        public PostCommitRelayTarget Describe(InstanceSubStateChangedEvent @event)
            => new(@event.Domain, @event.ParentInstanceId, @event.SubInstanceId,
                Sync: null, TimeSpan.FromMilliseconds(50));

        public Task<Result> RelayAsync(InstanceSubStateChangedEvent @event, CancellationToken cancellationToken)
            => gateway.UpdateSubFlowStateAsync(
                new SubFlowStateChangedInput
                {
                    ParentInstanceId = @event.ParentInstanceId,
                    SubInstanceId = @event.SubInstanceId,
                    Domain = @event.Domain,
                    Flow = @event.Flow,
                    Version = @event.Version,
                    NewState = @event.NewState,
                    PreviousState = @event.PreviousState,
                    NewStateType = (StateType)@event.NewStateType,
                    NewStateSubType = (StateSubType)@event.NewStateSubType,
                    ChangedAt = @event.ChangedAt
                },
                cancellationToken);
    }
}
