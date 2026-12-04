using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Results;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.ErrorHandling;
using BBT.Workflow.Execution.Persistence;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Pipeline.Steps;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting;
using BBT.Workflow.Shared;
using BBT.Workflow.Tasks.Coordinator;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.Execution.Transitions.Pipeline.Steps;

/// <summary>
/// Pins the contract of the three task steps (<see cref="RunOnExecuteTasksStep"/> and its OnEntry/OnExit twins) under
/// the single-commit hop: <b>a task step writes nothing</b> — not on success and not on failure. A failure's incident is
/// only recorded on the aggregate: an outcome that keeps the hop going commits it with the hop's flush, one that fails
/// the hop leaves it for the pipeline's fault write, which moves it onto the instance it faults (one failure, one
/// incident). The fault path's side of that contract is pinned in <c>TransitionPipelineTests</c>.
/// </summary>
public sealed class TaskStepIncidentPersistenceTests
{
    private const string Domain = "test-domain";
    private const string WorkflowKey = "test-workflow";
    private const string TaskKey = "failing-task";

    private readonly IInstanceRepository _instanceRepository = Substitute.For<IInstanceRepository>();
    private readonly ITaskCoordinatorExtended _taskCoordinator = Substitute.For<ITaskCoordinatorExtended>();
    private readonly RunOnExecuteTasksStep _step;

    public TaskStepIncidentPersistenceTests()
    {
        _step = new RunOnExecuteTasksStep(
            _taskCoordinator,
            Substitute.For<IScriptContextFactory>(),
            _instanceRepository,
            Substitute.For<IRuntimeInfoProvider>(),
            Substitute.For<ILogger<RunOnExecuteTasksStep>>());
    }

    [Fact]
    public async Task BoundaryAbort_RecordsTheIncidentOnTheAggregate_AndWritesNothing()
    {
        var context = CreateContext(out var instance);
        var error = CreateExecutionError();
        ArrangeTaskOutcome(TasksExecutionResult.WithBoundaryAction(
            context.Transition!.OnExecutionTasks.First(),
            BoundaryActionResult.Abort(
                Error.Failure("ErrorBoundaryAbort", "Error boundary aborted."),
                ErrorBoundaryLevel.Task,
                error)));

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        // The step reports failure so the pipeline faults the instance.
        result.IsSuccess.ShouldBeFalse();

        // One incident, the boundary's verdict, waiting on the aggregate for the fault write; nothing saved.
        var pending = instance.GetPendingIncidents().ShouldHaveSingleItem();
        pending.BoundaryAction.ShouldBe(nameof(ErrorAction.Abort));
        pending.BoundaryLevel.ShouldBe(nameof(ErrorBoundaryLevel.Task));
        pending.Task.ShouldBe(TaskKey);
        instance.HasActiveIncident.ShouldBeTrue();
        _instanceRepository.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public async Task BoundaryActionWithATransition_RecordsTheIncidentForTheHopFlushAndRoutesToFinalize()
    {
        var context = CreateContext(out var instance);
        var error = CreateExecutionError();
        ArrangeTaskOutcome(TasksExecutionResult.WithBoundaryAction(
            context.Transition!.OnExecutionTasks.First(),
            BoundaryActionResult.Transition("rollback-transition", ErrorAction.Rollback, ErrorBoundaryLevel.State, error)));

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.SkipToOrder.ShouldBe(LifecycleOrder.Finalize);
        context.Directives.NextTransition!.TransitionKey.ShouldBe("rollback-transition");

        // The hop goes on to Finalize: its flush commits the incident with the rest of the hop.
        instance.GetPendingIncidents().ShouldHaveSingleItem().BoundaryAction.ShouldBe(nameof(ErrorAction.Rollback));
        _instanceRepository.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnhandledTaskFailure_RecordsTheIncidentAndKeepsTheTaskError()
    {
        var context = CreateContext(out var instance);
        var error = CreateExecutionError();
        ArrangeTaskOutcome(TasksExecutionResult.Failure(context.Transition!.OnExecutionTasks.First(), error));

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error!.Code.ShouldBe(error.ToError().Code);

        var pending = instance.GetPendingIncidents().ShouldHaveSingleItem();
        // No boundary resolved it, so the row carries the raw error rather than a verdict.
        pending.BoundaryAction.ShouldBeNull();
        pending.ErrorCode.ShouldBe(error.NormalizedError.Code);
        instance.HasActiveIncident.ShouldBeTrue();
        _instanceRepository.ReceivedCalls().ShouldBeEmpty();
    }

    /// <summary>
    /// vnext#1257: when every failure in the hook was handled by an Ignore/Log boundary, the step
    /// continues — even into a target with no auto transitions — and records nothing. The removed
    /// "non-blocking failure" guard would have faulted it here with <c>NoAutoTransitions</c>.
    /// </summary>
    [Fact]
    public async Task FailuresHandledByTheBoundary_ContinueWithoutAFault()
    {
        var context = CreateContext(out var instance);
        ArrangeTaskOutcome(TasksExecutionResult.CompletedWithHandledFailures(
            [TaskExecutionSummary.Failure(TaskKey, "HttpTask", "downstream refused", 404, 0)]));

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.SkipToOrder.ShouldBeNull();
        instance.HasActiveIncident.ShouldBeFalse();
    }

    /// <summary>
    /// The success path writes nothing itself: the script's changes stay on the tracked aggregate and ride
    /// the hop's single flush (<see cref="IHopCommitter"/>).
    /// </summary>
    [Fact]
    public async Task A_successful_task_step_leaves_the_write_to_the_hop_flush()
    {
        var context = CreateContext(out _);
        ArrangeTaskOutcome(TasksExecutionResult.Success());

        var result = await _step.ExecuteAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        _instanceRepository.ReceivedCalls().ShouldBeEmpty();
    }

    private void ArrangeTaskOutcome(TasksExecutionResult outcome)
    {
        _taskCoordinator
            .ExecuteWithDetailsAsync(
                Arg.Any<IEnumerable<OnExecuteTask>>(),
                Arg.Any<Guid?>(),
                Arg.Any<TaskTrigger>(),
                Arg.Any<TaskExecutionOrigin>(),
                Arg.Any<ScriptContext>(),
                Arg.Any<Func<OnExecuteTask, TaskEngineExecutionOptions, TaskEngineExecutionOptions>?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<TasksExecutionResult>.Ok(outcome)));
    }

    private static ExecutionError CreateExecutionError() => new()
    {
        TaskKey = TaskKey,
        TaskType = "HttpTask",
        StatusCode = 500,
        ErrorMessage = "downstream refused",
        NormalizedError = new NormalizedError
        {
            Code = "500",
            Layer = ErrorLayer.Task,
            StatusCode = 500,
            Message = "downstream refused"
        }
    };

    private TransitionExecutionContext CreateContext(out Instance instance)
    {
        var instanceId = Guid.NewGuid();
        var workflow = CreateWorkflow();
        instance = Instance.Create(instanceId, WorkflowKey, "1.0.0");
        instance.ChangeState(workflow.GetState("state1").Value!);

        var transition = CreateTransitionWithOneTask();

        var context = new TransitionExecutionContext
        {
            InstanceId = instanceId,
            Domain = Domain,
            WorkflowKey = WorkflowKey,
            TransitionKey = transition.Key,
            Trigger = TriggerType.Manual,
            Actor = ExecutionActor.User,
            CorrelationId = Guid.NewGuid().ToString("N"),
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Workflow = workflow,
            Current = workflow.GetState("state1").Value!,
            Transition = transition,
            Instance = instance,
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16]
        };

        // Pre-seed the cached ScriptContext so the step never reaches IScriptContextFactory.
        context.Cache["ScriptContext"] = new ScriptContext.Builder(NullLogger<ScriptContext>.Instance)
            .SetWorkflow(workflow)
            .SetInstance(instance.CreateSnapshot())
            .Build();

        return context;
    }

    private static Transition CreateTransitionWithOneTask()
    {
        var json = $$"""
                     {
                         "key": "test-transition",
                         "from": "state1",
                         "target": "state2",
                         "triggerType": "Manual",
                         "versionStrategy": "Patch",
                         "labels": [],
                         "onExecutionTasks": [
                             {
                                 "order": 1,
                                 "task": { "key": "{{TaskKey}}", "domain": "{{Domain}}", "flow": "sys-tasks", "version": "1.0.0" },
                                 "mapping": { "code": "" }
                             }
                         ]
                     }
                     """;

        return JsonSerializer.Deserialize<Transition>(json, JsonOptions)!;
    }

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

        var workflow = JsonSerializer.Deserialize<Definitions.Workflow>(json, JsonOptions)!;
        workflow.SetReference(new Reference(WorkflowKey, Domain, "sys-flows", "1.0.0"));
        return workflow;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };
}
