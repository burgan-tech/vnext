using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Workflow.BackgroundJobs;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Pipeline.Steps;
using BBT.Workflow.Instances.Events;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Instances;

/// <summary>
/// Pins when a terminal instance still raises its cleanup event. The rule is conservative: the event is
/// dropped only when nothing can be left for <c>cancel-cleanup</c> to do.
/// </summary>
public class TerminalCleanupDeciderTests
{
    private readonly IInstanceJobRepository _jobs = Substitute.For<IInstanceJobRepository>();
    private readonly TerminalCleanupDecider _decider;

    public TerminalCleanupDeciderTests()
    {
        _decider = new TerminalCleanupDecider(_jobs, Substitute.For<ILogger<TerminalCleanupDecider>>());
    }

    private static State FinishState(bool withNotification = false)
    {
        var notifications = withNotification
            ? """, "notifications": [ { "mapping": { "code": "Y29kZQ==", "encoding": "Base64" } } ]"""
            : string.Empty;
        var json = $$"""
        { "key": "done", "stateType": "Finish", "subType": "Success", "versionStrategy": "Patch"{{notifications}} }
        """;
        return System.Text.Json.JsonSerializer.Deserialize<State>(json, JsonSerializerConstants.JsonOptions)!;
    }

    private static WorkflowTimeout Timeout() =>
        WorkflowTimeout.Create("abandoned", "cancelled", VersionStrategy.IncreasePatch.Code, "never", "PT15M");

    [Fact]
    public async Task Nothing_armed_and_no_lock_is_not_needed()
    {
        _jobs.AnyActiveExceptAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(false);

        var reason = await _decider.DecideAsync(
            InstanceFactory.CreateDefault(), Definitions.Workflow.Create(), FinishState(), CancellationToken.None);

        reason.ShouldBe(TerminalCleanupReason.NotNeeded);
        reason.RequiresCleanup().ShouldBeFalse();
    }

    [Fact]
    public async Task An_other_active_job_is_needed()
    {
        // Any kind: an armed timer, a long-poll ack fallback, a state notification, a stale row.
        _jobs.AnyActiveExceptAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);

        var reason = await _decider.DecideAsync(
            InstanceFactory.CreateDefault(), Definitions.Workflow.Create(), FinishState(), CancellationToken.None);

        reason.ShouldBe(TerminalCleanupReason.ActiveJobs);
    }

    [Fact]
    public async Task The_job_executing_now_is_excluded_from_the_probe()
    {
        var instance = InstanceFactory.CreateDefault();
        _jobs.AnyActiveExceptAsync(instance.Id, "tx-running", Arg.Any<CancellationToken>()).Returns(false);

        TerminalCleanupReason reason;
        using (RunningJobScope.Set("tx-running"))
        {
            reason = await _decider.DecideAsync(
                instance, Definitions.Workflow.Create(), FinishState(), CancellationToken.None);
        }

        reason.ShouldBe(TerminalCleanupReason.NotNeeded);
        await _jobs.Received(1).AnyActiveExceptAsync(instance.Id, "tx-running", Arg.Any<CancellationToken>());
        RunningJobScope.Current.ShouldBeNull();
    }

    [Fact]
    public async Task Outside_a_job_every_active_row_counts()
    {
        var instance = InstanceFactory.CreateDefault();

        await _decider.DecideAsync(instance, Definitions.Workflow.Create(), FinishState(), CancellationToken.None);

        await _jobs.Received(1).AnyActiveExceptAsync(instance.Id, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Tracked_resource_locks_are_needed_without_a_probe()
    {
        var instance = InstanceFactory.CreateDefault();
        instance.TrackResourceLock("txnlimit:a");

        var reason = await _decider.DecideAsync(instance, Definitions.Workflow.Create(), terminalState: null, CancellationToken.None);

        reason.ShouldBe(TerminalCleanupReason.ResourceLocks);
        await _jobs.DidNotReceiveWithAnyArgs().AnyActiveExceptAsync(default, default, default);
    }

    [Fact]
    public async Task A_flow_timeout_is_needed_because_the_start_request_arms_it_after_the_hop()
    {
        var workflow = Definitions.Workflow.Create();
        workflow.SetTimeout(Timeout());

        var reason = await _decider.DecideAsync(
            InstanceFactory.CreateDefault(), workflow, FinishState(), CancellationToken.None);

        reason.ShouldBe(TerminalCleanupReason.FlowTimeout);
        await _jobs.DidNotReceiveWithAnyArgs().AnyActiveExceptAsync(default, default, default);
    }

    [Fact]
    public async Task A_parent_timeout_override_is_needed()
    {
        var instance = InstanceFactory.CreateDefault();
        instance.ExtraProperties[DomainConsts.MetaDataKeys.TimeoutOverride] =
            System.Text.Json.JsonSerializer.Serialize(Timeout(), JsonSerializerConstants.JsonOptions);

        var reason = await _decider.DecideAsync(
            instance, Definitions.Workflow.Create(), FinishState(), CancellationToken.None);

        reason.ShouldBe(TerminalCleanupReason.FlowTimeout);
    }

    [Fact]
    public async Task A_malformed_timeout_override_is_needed()
    {
        var instance = InstanceFactory.CreateDefault();
        instance.ExtraProperties[DomainConsts.MetaDataKeys.TimeoutOverride] = "{not json";

        var reason = await _decider.DecideAsync(
            instance, Definitions.Workflow.Create(), FinishState(), CancellationToken.None);

        reason.ShouldBe(TerminalCleanupReason.FlowTimeout);
    }

    // ── Flow timeout firing: the arm is already behind this hop ────────────────────────────────────

    private static Definitions.Workflow WorkflowWithTimeout()
    {
        var workflow = Definitions.Workflow.Create();
        workflow.SetTimeout(Timeout());
        return workflow;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("domain")]
    public async Task The_instances_own_timeout_job_firing_lets_the_probe_decide(string? jobDomain)
    {
        var instance = InstanceFactory.CreateDefault();
        var timeoutJob = JobName.ForTimeout(instance.Id, jobDomain).Value;
        _jobs.AnyActiveExceptAsync(instance.Id, timeoutJob, Arg.Any<CancellationToken>()).Returns(false);

        TerminalCleanupReason reason;
        using (RunningJobScope.Set(timeoutJob))
        {
            reason = await _decider.DecideAsync(instance, WorkflowWithTimeout(), FinishState(), CancellationToken.None);
        }

        reason.ShouldBe(TerminalCleanupReason.NotNeeded);
        await _jobs.Received(1).AnyActiveExceptAsync(instance.Id, timeoutJob, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_instances_own_timeout_job_firing_still_publishes_for_an_other_active_job()
    {
        var instance = InstanceFactory.CreateDefault();
        var timeoutJob = JobName.ForTimeout(instance.Id).Value;
        _jobs.AnyActiveExceptAsync(instance.Id, timeoutJob, Arg.Any<CancellationToken>()).Returns(true);

        TerminalCleanupReason reason;
        using (RunningJobScope.Set(timeoutJob))
        {
            reason = await _decider.DecideAsync(instance, WorkflowWithTimeout(), terminalState: null, CancellationToken.None);
        }

        reason.ShouldBe(TerminalCleanupReason.ActiveJobs);
    }

    [Fact]
    public async Task The_instances_own_timeout_job_firing_still_publishes_for_a_parent_override()
    {
        var instance = InstanceFactory.CreateDefault();
        instance.ExtraProperties[DomainConsts.MetaDataKeys.TimeoutOverride] =
            System.Text.Json.JsonSerializer.Serialize(Timeout(), JsonSerializerConstants.JsonOptions);
        var timeoutJob = JobName.ForTimeout(instance.Id).Value;
        _jobs.AnyActiveExceptAsync(instance.Id, timeoutJob, Arg.Any<CancellationToken>()).Returns(false);

        TerminalCleanupReason reason;
        using (RunningJobScope.Set(timeoutJob))
        {
            // The override is armed by the same single start-request arm: once its job fires, nothing follows.
            reason = await _decider.DecideAsync(instance, Definitions.Workflow.Create(), FinishState(), CancellationToken.None);
        }

        reason.ShouldBe(TerminalCleanupReason.NotNeeded);
    }

    [Fact]
    public async Task An_other_instances_timeout_job_firing_keeps_the_flow_timeout_rule()
    {
        // A parent's timeout job driving this child (or the reverse) must not count as this instance's arm.
        var instance = InstanceFactory.CreateDefault();

        TerminalCleanupReason reason;
        using (RunningJobScope.Set(JobName.ForTimeout(Guid.NewGuid()).Value))
        {
            reason = await _decider.DecideAsync(instance, WorkflowWithTimeout(), FinishState(), CancellationToken.None);
        }

        reason.ShouldBe(TerminalCleanupReason.FlowTimeout);
        await _jobs.DidNotReceiveWithAnyArgs().AnyActiveExceptAsync(default, default, default);
    }

    [Theory]
    [InlineData("transition")]
    [InlineData("not-a-structured-name")]
    public async Task A_non_timeout_job_of_the_same_instance_keeps_the_flow_timeout_rule(string kind)
    {
        // The start-hop gap: the start job (or any other job) completes before the request tail arms
        // the timeout, so no timeout row exists yet and only the cleanup event can cancel it later.
        var instance = InstanceFactory.CreateDefault();
        var running = kind == "transition"
            ? JobName.ForAsyncTransition(instance.Id, "start", "go", Guid.NewGuid()).Value
            : kind;

        TerminalCleanupReason reason;
        using (RunningJobScope.Set(running))
        {
            reason = await _decider.DecideAsync(instance, WorkflowWithTimeout(), FinishState(), CancellationToken.None);
        }

        reason.ShouldBe(TerminalCleanupReason.FlowTimeout);
    }

    [Fact]
    public async Task A_terminal_state_notification_is_needed_because_the_settlement_arms_it_after_the_hop()
    {
        var reason = await _decider.DecideAsync(
            InstanceFactory.CreateDefault(), Definitions.Workflow.Create(), FinishState(withNotification: true),
            CancellationToken.None);

        reason.ShouldBe(TerminalCleanupReason.StateNotification);
    }

    [Fact]
    public async Task A_failed_probe_keeps_the_event()
    {
        _jobs.AnyActiveExceptAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("current transaction is aborted"));

        var reason = await _decider.DecideAsync(
            InstanceFactory.CreateDefault(), Definitions.Workflow.Create(), terminalState: null, CancellationToken.None);

        reason.ShouldBe(TerminalCleanupReason.ProbeFailed);
        reason.RequiresCleanup().ShouldBeTrue();
    }

    // ── HandleFinishStep wiring ────────────────────────────────────────────────────────────────────

    private static TransitionExecutionContext FinishContext(Instance instance, string transitionKey = "go")
    {
        var transition = Transition.Create(transitionKey, "work", "done", TriggerType.Automatic, "Patch");
        return new TransitionExecutionContext
        {
            InstanceId = instance.Id,
            Domain = "domain",
            WorkflowKey = instance.Flow,
            TransitionKey = transition.Key,
            Trigger = TriggerType.Automatic,
            CorrelationId = Guid.NewGuid().ToString("N"),
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Workflow = Definitions.Workflow.Create(),
            Current = StateFactory.CreateDefault("work"),
            Headers = new Dictionary<string, string?>(),
            Target = StateFactory.CreateDefault("done", StateType.Finish),
            Transition = transition,
            Instance = instance,
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16]
        };
    }

    private static Instance SubFlowChild()
    {
        var instance = InstanceFactory.CreateDefault();
        instance.ExtraProperties[DomainConsts.MetaDataKeys.FlowType] = WorkflowType.SubFlow.Code;
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Id] = Guid.NewGuid().ToString();
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Domain] = "test-domain";
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Flow] = "parent-flow";
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Version] = "1.0.0";
        return instance;
    }

    private static async Task<List<object>> RunFinishAsync(Instance instance, ITerminalCleanupDecider? decider)
    {
        var step = new HandleFinishStep(
            Substitute.For<IInstanceRepository>(), Substitute.For<ILogger<HandleFinishStep>>(),
            cleanupDecider: decider);
        var context = FinishContext(instance);

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        instance.Status.ShouldBe(InstanceStatus.Completed);
        return context.Directives.ConsumeDeferredEvents().Select(x => (object)x.Event).ToList();
    }

    private static ITerminalCleanupDecider DeciderAnswering(TerminalCleanupReason reason)
    {
        var decider = Substitute.For<ITerminalCleanupDecider>();
        decider.DecideAsync(Arg.Any<Instance>(), Arg.Any<Definitions.Workflow>(), Arg.Any<State?>(), Arg.Any<CancellationToken>())
            .Returns(reason);
        return decider;
    }

    [Fact]
    public async Task Finish_with_nothing_to_clean_raises_no_cleanup_event_but_still_tells_the_parent()
    {
        var events = await RunFinishAsync(SubFlowChild(), DeciderAnswering(TerminalCleanupReason.NotNeeded));

        events.OfType<InstanceCompletedCleanupEvent>().ShouldBeEmpty();
        events.OfType<InstanceSubCompletedEvent>().ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(TerminalCleanupReason.ActiveJobs)]
    [InlineData(TerminalCleanupReason.ResourceLocks)]
    [InlineData(TerminalCleanupReason.FlowTimeout)]
    [InlineData(TerminalCleanupReason.StateNotification)]
    [InlineData(TerminalCleanupReason.ProbeFailed)]
    public async Task Finish_with_anything_to_clean_raises_the_cleanup_event(TerminalCleanupReason reason)
    {
        var events = await RunFinishAsync(InstanceFactory.CreateDefault(), DeciderAnswering(reason));

        events.OfType<InstanceCompletedCleanupEvent>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Finish_without_a_decider_raises_the_cleanup_event_as_before()
    {
        var events = await RunFinishAsync(InstanceFactory.CreateDefault(), decider: null);

        events.OfType<InstanceCompletedCleanupEvent>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Finish_asks_the_decider_about_the_state_it_completes_in()
    {
        var decider = DeciderAnswering(TerminalCleanupReason.NotNeeded);
        var instance = InstanceFactory.CreateDefault();

        await RunFinishAsync(instance, decider);

        await decider.Received(1).DecideAsync(
            instance, Arg.Any<Definitions.Workflow>(), Arg.Is<State?>(s => s != null && s.Key == "done"),
            Arg.Any<CancellationToken>());
    }
}
