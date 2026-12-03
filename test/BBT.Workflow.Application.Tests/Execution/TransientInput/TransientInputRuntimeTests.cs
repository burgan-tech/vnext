using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution.ErrorHandling;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Pipeline.Steps;
using BBT.Workflow.Execution.Strategies;
using BBT.Workflow.Execution.Transitions.Factory;
using BBT.Workflow.Execution.Validation;
using BBT.Workflow.Files;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Scripting;
using BBT.Workflow.Shared;
using BBT.Workflow.Tasks;
using BBT.Workflow.Tasks.Coordinator;
using BBT.Workflow.Tasks.Executors;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Execution.TransientInputTests;

/// <summary>
/// vnext#1237 in the application layer: who may read the values, that such a transition never runs asynchronously, and
/// that error text produced where the values were readable is withheld at its origin.
/// </summary>
public class TransientInputRuntimeTests
{
    private const string Secret = "VALUE-1234";

    private static TransientInputValues Values() => new(new Dictionary<string, string> { ["password"] = Secret });

    private static Transition DeclaringTransition(string key = "login")
    {
        var transition = Transition.Create(key, null, "done", TriggerType.Manual, VersionStrategy.IncreasePatch.Code);
        transition.SetTransientInput(new[] { "password" });
        return transition;
    }

    // ── who reads the values: an onExecute task's INPUT mapping only ────────────────────────────

    private sealed class PhaseProbe() : TaskExecutorBase<ScriptTask>(NullLogger.Instance)
    {
        public override TaskType TaskType => TaskType.Script;
        public string? SeenInInput { get; private set; } = "unset";
        public string? SeenInInvoke { get; private set; } = "unset";
        public string? SeenInOutput { get; private set; } = "unset";

        protected override Task<Result<ScriptResponse?>> PrepareInputAsync(
            ScriptTask task, TaskExecutorContext context, CancellationToken cancellationToken)
        {
            SeenInInput = context.ScriptContext.TransientInput.GetString("password");
            return Task.FromResult(Result<ScriptResponse?>.Ok(null));
        }

        protected override Task<Result<BBT.Workflow.Tasks.TaskInvocationResult>> InvokeAsync(
            ScriptTask task, TaskExecutorContext context, CancellationToken ct)
        {
            SeenInInvoke = context.ScriptContext.TransientInput.GetString("password");
            return Task.FromResult(Result<BBT.Workflow.Tasks.TaskInvocationResult>.Ok(new BBT.Workflow.Tasks.TaskInvocationResult { IsSuccess = true }));
        }

        protected override Task<Result<object?>> ProcessOutputAsync(
            ScriptTask task, BBT.Workflow.Tasks.TaskInvocationResult invocationResult, TaskExecutorContext context, CancellationToken cancellationToken)
        {
            SeenInOutput = context.ScriptContext.TransientInput.GetString("password");
            return Task.FromResult(Result<object?>.Ok(null));
        }
    }

    [Fact]
    public async Task TheValues_AreReadableInTheInputMapping_Only()
    {
        var probe = new PhaseProbe();
        var context = BBT.Workflow.Tasks.TestTaskContexts.ScriptTaskWithoutMapping() with { TransientInput = Values() };

        (await probe.ExecuteAsync(context)).IsSuccess.ShouldBeTrue();

        probe.SeenInInput.ShouldBe(Secret);
        probe.SeenInInvoke.ShouldBeNull();
        probe.SeenInOutput.ShouldBeNull();
        context.ScriptContext.TransientInput.ShouldBeSameAs(TransientInputValues.Empty);
    }

    [Fact]
    public async Task WithoutTheValues_TheInputMappingSeesNone()
    {
        var probe = new PhaseProbe();

        (await probe.ExecuteAsync(BBT.Workflow.Tasks.TestTaskContexts.ScriptTaskWithoutMapping())).IsSuccess.ShouldBeTrue();

        probe.SeenInInput.ShouldBeNull();
    }

    [Fact]
    public void OnExecuteRefiner_AddsTheValues_OnTopOfTheCallerRefiner()
    {
        var values = Values();
        var task = OnExecuteTask.Create(1, new Reference("t", "d", "sys-tasks", "1.0.0"), null);
        Func<OnExecuteTask, TaskEngineExecutionOptions, TaskEngineExecutionOptions> caller =
            (_, options) => options with { JournalTaskKey = "by-caller" };

        var refined = RunOnExecuteTasksStep.WithTransientInput(caller, values)!(task, TaskEngineExecutionOptions.Default);
        refined.TransientInput.ShouldBeSameAs(values);
        refined.JournalTaskKey.ShouldBe("by-caller");

        RunOnExecuteTasksStep.WithTransientInput(null, values)!(task, TaskEngineExecutionOptions.Default)
            .TransientInput.ShouldBeSameAs(values);
        RunOnExecuteTasksStep.WithTransientInput(caller, null).ShouldBeSameAs(caller);
        RunOnExecuteTasksStep.WithTransientInput(null, null).ShouldBeNull();
    }

    // ── never asynchronous ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AsyncAccept_RefusesADeclaringTransition_BeforeValidationAndAnyWrite()
    {
        var context = new TransitionExecutionContext
        {
            InstanceId = Guid.NewGuid(), Domain = "d", WorkflowKey = "f", TransitionKey = "login",
            Transition = DeclaringTransition(), CorrelationId = "c", ExecutionChainId = "e", TraceId = "t", SpanId = "s"
        };
        var factory = Substitute.For<ITransitionContextFactory>();
        factory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionExecutionContext>.Ok(context));
        var validation = Substitute.For<ITransitionValidationService>();
        var files = Substitute.For<IFileAdmission>();
        var jobs = Substitute.For<IInstanceJobRepository>();
        var gateway = Substitute.For<BBT.Workflow.Execution.Continuations.ITransitionEnqueueGateway>();
        var admission = Substitute.For<ITransitionAdmissionService>();
        var strategy = new AsyncTransitionStrategy(
            factory, jobs, validation, Substitute.For<IUnitOfWorkManager>(), admission, gateway, files,
            Options.Create(new WorkflowExecutionOptions()), NullLogger<AsyncTransitionStrategy>.Instance);

        var result = await strategy.ExecuteAsync(
            new WorkflowExecutionContext { Domain = "d", InstanceId = context.InstanceId.ToString(), WorkflowKey = "f", TransitionKey = "login" },
            CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.TransientInputRequiresSync);
        await validation.DidNotReceiveWithAnyArgs().ValidateAsync(default!, default);
        await files.DidNotReceiveWithAnyArgs().ApplyAsync(default!, default!, default);
        admission.ReceivedCalls().ShouldBeEmpty();
        gateway.ReceivedCalls().ShouldBeEmpty();
        jobs.ReceivedCalls().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RequestMode_IsSyncForADeclaringTransition_WhateverTheCallerOrRelaySays(bool callerSync, bool relayed)
    {
        var workflow = WorkflowWith(DeclaringTransition());
        var input = new BBT.Workflow.Instances.TransitionInput("d", "f", null, sync: callerSync)
        {
            SuppressResponseEnrichment = relayed
        };

        var (caller, effective) = BBT.Workflow.Instances.TransitionRequestMode.Resolve(workflow, "login", input, "state1");

        caller.ShouldBe(callerSync ? ExecMode.Sync : ExecMode.Async);
        effective.ShouldBe(ExecMode.Sync);
    }

    [Fact]
    public void RequestMode_OfAnOrdinaryTransition_IsUnchanged()
    {
        var workflow = WorkflowWith(Transition.Create("plain", null, "done", TriggerType.Manual, VersionStrategy.IncreasePatch.Code));
        var input = new BBT.Workflow.Instances.TransitionInput("d", "f", null, sync: false);

        BBT.Workflow.Instances.TransitionRequestMode.Resolve(workflow, "plain", input, "state1").Effective.ShouldBe(ExecMode.Async);
        BBT.Workflow.Instances.TransitionRequestMode.Resolve(
                workflow, "plain", new BBT.Workflow.Instances.TransitionInput("d", "f", null, sync: false) { SuppressResponseEnrichment = true },
                "state1")
            .Effective.ShouldBe(ExecMode.Async);
    }

    /// <summary>
    /// A key may be declared on several states (#1334): the mode follows the declaration of the state the instance is in —
    /// the transition the pipeline will run — never the first one in definition order.
    /// </summary>
    [Theory]
    [InlineData("state1", true)]
    [InlineData("other", false)]
    [InlineData(null, true)] // no state known: the state-blind lookup finds state1's (first) declaration
    public void RequestMode_FollowsTheCurrentStatesDeclaration(string? currentState, bool declaringRuns)
    {
        var workflow = WorkflowWith(DeclaringTransition("submit"));
        AddState(workflow, "other", Transition.Create("submit", null, "done", TriggerType.Manual, VersionStrategy.IncreasePatch.Code));
        var input = new BBT.Workflow.Instances.TransitionInput("d", "f", null, sync: false);

        BBT.Workflow.Instances.TransitionRequestMode.Resolve(workflow, "submit", input, currentState).Effective
            .ShouldBe(declaringRuns ? ExecMode.Sync : ExecMode.Async);
    }

    [Fact]
    public void RequestMode_FindsADeclarationThatIsNotTheFirstInDefinitionOrder()
    {
        var workflow = WorkflowWith(Transition.Create("submit", null, "done", TriggerType.Manual, VersionStrategy.IncreasePatch.Code));
        AddState(workflow, "other", DeclaringTransition("submit"));
        var input = new BBT.Workflow.Instances.TransitionInput("d", "f", null, sync: false);

        BBT.Workflow.Instances.TransitionRequestMode.Resolve(workflow, "submit", input, "other").Effective.ShouldBe(ExecMode.Sync);
        BBT.Workflow.Instances.TransitionRequestMode.Resolve(workflow, "submit", input, "state1").Effective.ShouldBe(ExecMode.Async);
    }

    [Theory]
    [InlineData(false, "state1", ExecMode.Sync)]
    [InlineData(true, "state1", ExecMode.Sync)]
    [InlineData(false, "other", ExecMode.Async)] // the failed hop started where the key does not declare it
    [InlineData(true, "other", ExecMode.Sync)]
    public void RetryMode_IsSyncForADeclaringHop_ResolvedInTheStateItStartedFrom(bool callerSync, string fromState, ExecMode expected)
    {
        var workflow = WorkflowWith(DeclaringTransition("submit"));
        AddState(workflow, "other", Transition.Create("submit", null, "done", TriggerType.Manual, VersionStrategy.IncreasePatch.Code));
        var failed = InstanceTransition.Create(Guid.NewGuid(), Guid.NewGuid(), "submit", fromState, TriggerType.Manual,
            new JsonData("{}"), new JsonData("{}"));

        BBT.Workflow.Instances.InstanceRetryAppService.ResolveRetryMode(workflow, failed, callerSync).ShouldBe(expected);
    }

    [Fact]
    public void RetryMode_OfAKeyTheDefinitionNoLongerHas_IsTheCallers()
    {
        var workflow = WorkflowWith(DeclaringTransition("submit"));
        var failed = InstanceTransition.Create(Guid.NewGuid(), Guid.NewGuid(), "removed", "state1", TriggerType.Manual,
            new JsonData("{}"), new JsonData("{}"));

        BBT.Workflow.Instances.InstanceRetryAppService.ResolveRetryMode(workflow, failed, callerSync: false).ShouldBe(ExecMode.Async);
    }

    private static void AddState(Definitions.Workflow workflow, string key, Transition transition)
    {
        var json = $$"""{ "key": "{{key}}", "type": "P", "transitions": [] }""";
        var state = JsonSerializer.Deserialize<State>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        })!;
        state.AddTransition(transition);
        workflow.AddState(state);
    }

    // ── error text withheld at its origin ───────────────────────────────────────────────────────

    [Fact]
    public void ScriptFailure_InsideTheHop_IsWithheld_AndTheCauseIsAStandIn()
    {
        using var context = new ScriptContext(NullLogger<ScriptContext>.Instance);
        var thrown = new FormatException($"The input string '{Secret}' was not in a correct format.");

        Error error;
        using (TransientInputDiagnostics.Begin())
            error = ScriptDiagnostics.TaskScriptError(context, thrown, "Http task input handler failed");

        error.Message.ShouldBe($"Http task input handler failed: {TransientInputDiagnostics.WithheldText}");
        context.FailureCause.ShouldBeOfType<WithheldDiagnosticsException>().ToString().ShouldNotContain(Secret);
    }

    [Fact]
    public void ScriptFailure_OutsideTheHop_KeepsItsText()
    {
        using var context = new ScriptContext(NullLogger<ScriptContext>.Instance);
        var thrown = new FormatException($"bad {Secret}");

        var error = ScriptDiagnostics.TaskScriptError(context, thrown, "failed");

        error.Message.ShouldNotBeNull().ShouldContain(Secret);
        context.FailureCause.ShouldBeSameAs(thrown);
    }

    [Fact]
    public void ErrorFactory_InsideTheHop_WithholdsEveryText()
    {
        var factory = new ExecutionErrorFactory(new ErrorNormalizer());
        ExecutionError fromException, fromError, fromResponse;
        using (TransientInputDiagnostics.Begin())
        {
            fromException = factory.CreateFromException(new InvalidOperationException($"boom {Secret}"), "t", "Http", 1);
            fromError = factory.CreateFromError(Error.Failure("Task:X", $"bad {Secret}"), "t", "Http", 1);
            fromResponse = factory.CreateFromResponse(
                new StandardTaskResponse { IsSuccess = false, StatusCode = 400, ErrorMessage = $"echo {Secret}", TaskType = "Http" },
                "t", "Http", 1);
        }

        foreach (var error in new[] { fromException, fromError, fromResponse })
        {
            error.ErrorMessage.ShouldBe(TransientInputDiagnostics.WithheldText);
            error.NormalizedError!.Message.ShouldNotContain(Secret);
        }

        fromException.StackTrace!.ShouldNotContain(Secret);
        fromException.StackTrace.ShouldNotBeNull().ShouldContain("System.InvalidOperationException");
        fromResponse.StatusCode.ShouldBe(400);
    }

    [Fact]
    public void ErrorFactory_OutsideTheHop_KeepsTheText()
    {
        var error = new ExecutionErrorFactory(new ErrorNormalizer())
            .CreateFromError(Error.Failure("Task:X", $"bad {Secret}"), "t", "Http", 1);
        error.ErrorMessage.ShouldNotBeNull().ShouldContain(Secret);
    }

    [Fact]
    public void TaskSpanEvents_InsideTheHop_AreWithheld()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("transient-input-runtime-tests");
        using var activity = source.StartActivity("task")!;

        using (TransientInputDiagnostics.Begin())
        {
            TaskExecutionActivityHelper.SetError(activity, $"failed {Secret}", "Type", 400);
            TaskExecutionActivityHelper.AddFailedEvent(activity, $"failed {Secret}", "Type", 400);
            TaskExecutionActivityHelper.AddRetryEvent(activity, 1, 3, $"retry {Secret}", TimeSpan.FromMilliseconds(5));
        }

        activity.StatusDescription.ShouldBe(TransientInputDiagnostics.WithheldText);
        foreach (var ev in activity.Events)
            string.Join(" ", ev.Tags.Select(t => t.Value?.ToString())).ShouldNotContain(Secret);
    }

    [Fact]
    public void TaskInvocationWithholding_OnTheExecutionHost_FollowsTheRequestFlag()
    {
        TaskInvocationWithholding.IsWithholding.ShouldBeFalse();
        TaskInvocationWithholding.Url($"https://h/x?otp={Secret}").ShouldNotBeNull().ShouldContain(Secret);

        using (TaskInvocationWithholding.BeginIf(true))
        {
            TaskInvocationWithholding.Text($"bad {Secret}").ShouldBe(TaskInvocationWithholding.WithheldText);
            TaskInvocationWithholding.Url($"https://api.local:9/x?otp={Secret}")
                .ShouldBe($"https://api.local:9/{TaskInvocationWithholding.WithheldText}");
            TaskInvocationWithholding.Url("not a url").ShouldBe(TaskInvocationWithholding.WithheldText);
        }

        using (TaskInvocationWithholding.BeginIf(false))
            TaskInvocationWithholding.Text("kept").ShouldBe("kept");
        TaskInvocationWithholding.IsWithholding.ShouldBeFalse();
    }

    [Fact]
    public void TheWireRequestsCarryTheFlag()
    {
        var orchestrationSide = new BBT.Workflow.Tasks.TaskInvokeRequest
        {
            Envelope = new BBT.Workflow.Tasks.TaskEnvelope
            {
                TaskType = "Http", TaskKey = "t", Binding = JsonDocument.Parse("{}").RootElement.Clone()
            },
            WithholdDiagnostics = true
        };
        var json = JsonSerializer.Serialize(orchestrationSide, JsonSerializerConstants.JsonOptions);
        json.ShouldContain("\"withholdDiagnostics\":true");
        JsonSerializer.Deserialize<TaskInvokeRequest>(json, JsonSerializerConstants.JsonOptions)!
            .WithholdDiagnostics.ShouldBeTrue();
    }

    private static Definitions.Workflow WorkflowWith(Transition transition)
    {
        var json = """
        {
            "type": "F", "timeout": null, "labels": [], "functions": [], "features": [],
            "states": [ { "key": "state1", "type": "P", "transitions": [] }, { "key": "done", "type": "F", "transitions": [] } ],
            "sharedTransitions": [], "extensions": [],
            "startTransition": {"key": "start", "from": null, "target": "state1", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null}
        }
        """;
        var workflow = JsonSerializer.Deserialize<Definitions.Workflow>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        })!;
        workflow.SetReference(new Reference("f", "d", "sys-flows", "1.0.0"));
        workflow.States.Single(s => s.Key == "state1").AddTransition(transition);
        return workflow;
    }
}
