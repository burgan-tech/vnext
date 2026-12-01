using System;
using System.Threading;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Pipeline.Steps;
using BBT.Workflow.Instances;
using BBT.Workflow.Scripting;
using BBT.Workflow.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.Execution.Transitions.Pipeline.Steps;

/// <summary>
/// Unit tests for <see cref="ClearBusyOnResumeStep"/>.
/// On the subflow-resume path the state is established here (ChangeStateStep is skipped), so the
/// cached ScriptContext snapshot must be re-based to the resumed state for downstream consumers.
/// </summary>
public class ClearBusyOnResumeStepTests
{
    private const string Domain = "test-domain";
    private const string WorkflowKey = "test-workflow";

    private readonly IInstanceCorrelationRepository _correlations = Substitute.For<IInstanceCorrelationRepository>();
    private readonly ClearBusyOnResumeStep _step;

    public ClearBusyOnResumeStepTests()
    {
        _step = new ClearBusyOnResumeStep(_correlations, NullLogger<ClearBusyOnResumeStep>.Instance);
    }

    [Fact]
    public void Order_ShouldBeClearBusyOnResumeStep()
    {
        _step.Order.ShouldBe(LifecycleOrder.ClearBusyOnResumeStep);
    }

    [Fact]
    public async Task ExecuteAsync_OnSubFlowResume_ShouldRefreshCachedScriptContextToResumedState()
    {
        // Arrange: instance resumed in state2; cached ScriptContext still frozen at state1.
        var instanceId = Guid.NewGuid();
        var workflow = CreateWorkflow();
        var instance = Instance.Create(instanceId, WorkflowKey, "1.0.0");
        instance.ChangeState(workflow.GetState("state1").Value!);

        var scriptContext = new ScriptContext.Builder(NullLogger<ScriptContext>.Instance)
            .SetWorkflow(workflow)
            .SetInstance(instance.CreateSnapshot())
            .Build();
        scriptContext.Instance!.CurrentState.ShouldBe("state1");

        // Now the instance is actually resumed in state2.
        instance.ChangeState(workflow.GetState("state2").Value!);

        var context = new TransitionExecutionContext
        {
            InstanceId = instanceId,
            Domain = Domain,
            WorkflowKey = WorkflowKey,
            TransitionKey = "resume",
            Trigger = TriggerType.Manual,
            Actor = ExecutionActor.System,
            CorrelationId = Guid.NewGuid().ToString("N"),
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Workflow = workflow,
            Current = workflow.GetState("state2").Value!,
            Instance = instance,
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16]
        };
        context.Cache["ScriptContext"] = scriptContext;
        context.Directives.MarkAsSubFlowResume();

        // Act
        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        ((ScriptContext)context.Cache["ScriptContext"]!).Instance!.CurrentState.ShouldBe("state2");
    }

    [Fact]
    public async Task ExecuteAsync_OnLongPollAckResume_WhenAwaiting_ShouldClearTokenAndContinue()
    {
        // Arrange: instance paused on state2 with an armed acknowledge token.
        var instanceId = Guid.NewGuid();
        var workflow = CreateWorkflow();
        var instance = Instance.Create(instanceId, WorkflowKey, "1.0.0");
        instance.ChangeState(workflow.GetState("state2").Value!);
        instance.ArmLongPollAck(Guid.NewGuid());
        instance.IsAwaitingLongPollAck.ShouldBeTrue();

        var context = CreateContext(instanceId, workflow, instance);
        context.Directives.MarkAsLongPollAckResume();

        // Act
        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        // Assert: token cleared, pipeline continues into the epilogue.
        result.IsSuccess.ShouldBeTrue();
        result.Value!.StopPipeline.ShouldBeFalse();
        instance.IsAwaitingLongPollAck.ShouldBeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_OnLongPollAckResume_WhenNotAwaiting_ShouldStop()
    {
        // Arrange: a redundant resume (acknowledge already consumed the token).
        var instanceId = Guid.NewGuid();
        var workflow = CreateWorkflow();
        var instance = Instance.Create(instanceId, WorkflowKey, "1.0.0");
        instance.ChangeState(workflow.GetState("state2").Value!);
        instance.IsAwaitingLongPollAck.ShouldBeFalse();

        var context = CreateContext(instanceId, workflow, instance);
        context.Directives.MarkAsLongPollAckResume();

        // Act
        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        // Assert: stops as a safe no-op; epilogue is not re-run.
        result.IsSuccess.ShouldBeTrue();
        result.Value!.StopPipeline.ShouldBeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_OnSubProcessWake_SetsTheTargetOnly_AndResolvesNoStatus()
    {
        // vnext#1259: the wake evaluates the state the parent rests in. It owns nothing, so no status is resolved and no
        // settlement marker is stamped here.
        var workflow = CreateWorkflow();
        var instance = Instance.Create(Guid.NewGuid(), WorkflowKey, "1.0.0");
        instance.ChangeState(workflow.GetState("state2").Value!);
        var context = CreateContext(instance.Id, workflow, instance);
        context.Directives.MarkAsSubProcessWake("state2");

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.StopPipeline.ShouldBeFalse();
        context.Target!.Key.ShouldBe("state2");
        context.Directives.ResolvedStatus.ShouldBeNull();
        await _correlations.DidNotReceiveWithAnyArgs().TryMarkSettledAsync(default, default, default, default);
    }

    [Fact]
    public async Task ExecuteAsync_OnSubProcessWake_WhenTheParentMovedOn_Stops()
    {
        // The hop that moved the parent evaluated its own automatic transitions; nothing is left for the wake.
        var workflow = CreateWorkflow();
        var instance = Instance.Create(Guid.NewGuid(), WorkflowKey, "1.0.0");
        instance.ChangeState(workflow.GetState("state1").Value!);
        var context = CreateContext(instance.Id, workflow, instance);
        context.Directives.MarkAsSubProcessWake("state2");

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.StopPipeline.ShouldBeTrue();
    }

    private static TransitionExecutionContext CreateContext(
        Guid instanceId, Definitions.Workflow workflow, Instance instance)
        => new()
        {
            InstanceId = instanceId,
            Domain = Domain,
            WorkflowKey = WorkflowKey,
            TransitionKey = "resume",
            Trigger = TriggerType.Manual,
            Actor = ExecutionActor.System,
            CorrelationId = Guid.NewGuid().ToString("N"),
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Workflow = workflow,
            Current = workflow.GetState("state2").Value!,
            Instance = instance,
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16]
        };

    private static Definitions.Workflow CreateWorkflow()
    {
        var json = """
                   {
                       "type": "F",
                       "timeout": null,
                       "labels": [],
                       "functions": [],
                       "features": [],
                       "states": [
                           { "key": "state1", "stateType": "Intermediate", "transitions": [] },
                           { "key": "state2", "stateType": "Intermediate", "transitions": [] }
                       ],
                       "sharedTransitions": [],
                       "extensions": [],
                       "startTransition": {"key": "start", "from": null, "target": "state1", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null}
                   }
                   """;

        var options = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        var workflow = System.Text.Json.JsonSerializer.Deserialize<Definitions.Workflow>(json, options)!;
        workflow.SetReference(new Reference(WorkflowKey, Domain, "sys-flows", "1.0.0"));
        return workflow;
    }

    [Fact]
    public async Task ExecuteAsync_OnSubFlowResumeWithTerminalOutcome_ShouldStampSettlementMarkerInThisHop()
    {
        // The completion relay hands the outcome in so the marker rides this hop's unit of work
        // instead of a separate one after the resume.
        var workflow = CreateWorkflow();
        var instance = Instance.Create(Guid.NewGuid(), WorkflowKey, "1.0.0");
        instance.ChangeState(workflow.GetState("state2").Value!);
        var subInstanceId = Guid.NewGuid();
        var settledAt = new DateTime(2026, 11, 3, 7, 24, 55, DateTimeKind.Utc);
        var context = CreateContext(workflow, instance);
        context.Directives.MarkAsSubFlowResume(subInstanceId, SubItemTerminalOutcome.Completed, settledAt);

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _correlations.Received(1).TryMarkSettledAsync(
            subInstanceId, SubItemTerminalOutcome.Completed, settledAt, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_OnSubFlowResumeWithoutTerminalOutcome_ShouldLeaveTheMarkerToTheCaller()
    {
        var workflow = CreateWorkflow();
        var instance = Instance.Create(Guid.NewGuid(), WorkflowKey, "1.0.0");
        instance.ChangeState(workflow.GetState("state2").Value!);
        var context = CreateContext(workflow, instance);
        context.Directives.MarkAsSubFlowResume(Guid.NewGuid());

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _correlations.DidNotReceiveWithAnyArgs().TryMarkSettledAsync(default, default, default, default);
    }

    [Fact]
    public async Task ExecuteAsync_WhenTheMarkerWriteThrows_ShouldStillContinue()
    {
        // The marker only feeds the duplicate-delivery fast path; its failure must not fail the resume.
        var workflow = CreateWorkflow();
        var instance = Instance.Create(Guid.NewGuid(), WorkflowKey, "1.0.0");
        instance.ChangeState(workflow.GetState("state2").Value!);
        var context = CreateContext(workflow, instance);
        context.Directives.MarkAsSubFlowResume(Guid.NewGuid(), SubItemTerminalOutcome.Completed, DateTime.UtcNow);
        _correlations.TryMarkSettledAsync(default, default, default, default)
            .ReturnsForAnyArgs<Task<bool>>(_ => throw new InvalidOperationException("db down"));

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.StopPipeline.ShouldBeFalse();
    }

    private static TransitionExecutionContext CreateContext(Definitions.Workflow workflow, Instance instance) => new()
    {
        InstanceId = instance.Id,
        Domain = Domain,
        WorkflowKey = WorkflowKey,
        TransitionKey = "resume",
        Trigger = TriggerType.Manual,
        Actor = ExecutionActor.System,
        CorrelationId = Guid.NewGuid().ToString("N"),
        ExecutionChainId = Guid.NewGuid().ToString("N"),
        RequestedAt = DateTimeOffset.UtcNow,
        Workflow = workflow,
        Current = workflow.GetState("state2").Value!,
        Instance = instance,
        TraceId = Guid.NewGuid().ToString("N"),
        SpanId = Guid.NewGuid().ToString("N")[..16]
    };
}
