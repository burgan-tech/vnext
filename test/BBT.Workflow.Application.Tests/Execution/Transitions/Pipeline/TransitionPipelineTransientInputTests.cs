using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Clock;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Workflow.BackgroundJobs;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Continuations;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.PostCommit;
using BBT.Workflow.Execution.Validation;
using BBT.Workflow.Instances;
using BBT.Workflow.Scripting;
using BBT.Workflow.Shared;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.Execution.Transitions.Pipeline;

/// <summary>
/// vnext#1237 at the pipeline: a request for a transition that declares <c>transientInput</c> is admitted at intake (the
/// declared fields leave the payload, the workflow context's payload and the raw body, and go into the hop's holder),
/// the declaring hop runs inside the withholding scope, and when the hop ends the scope closes and the values are dropped —
/// so a chained automatic hop neither sees the values nor loses its own error text.
/// </summary>
public sealed class TransitionPipelineTransientInputTests
{
    private const string Secret = "VALUE-1234";
    private const string Declaring = "submit";

    private readonly ILogger<TransitionPipeline> _logger = Substitute.For<ILogger<TransitionPipeline>>();
    private readonly ILogger<TransitionExecutor> _executorLogger = Substitute.For<ILogger<TransitionExecutor>>();
    private readonly ITransitionContextFactory _contextFactory = Substitute.For<ITransitionContextFactory>();
    private readonly ITransitionValidationService _validation = Substitute.For<ITransitionValidationService>();
    private readonly ITransitionAdmissionService _admission = Substitute.For<ITransitionAdmissionService>();
    private readonly IInstanceRepository _instances = Substitute.For<IInstanceRepository>();
    private readonly IInstanceJobRepository _jobs = Substitute.For<IInstanceJobRepository>();
    private readonly IRequestRawBodyProvider _rawBody = Substitute.For<IRequestRawBodyProvider>();
    private readonly BBT.Workflow.Files.IFileAdmission _files = Substitute.For<BBT.Workflow.Files.IFileAdmission>();
    private readonly List<ITransitionStep> _steps = [];
    private readonly List<(string TransitionKey, int Order, bool Withholding, string? Value, string? Data)> _seen = [];
    private readonly TransitionPipeline _pipeline;

    public TransitionPipelineTransientInputTests()
    {
        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(new DateTime(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc));
        _jobs.GetListActiveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new List<InstanceJob>());
        _admission.CheckAdmission(Arg.Any<TransitionExecutionContext>()).Returns(Result.Ok());
        _admission.ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result.Ok());
        _admission.TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result.Ok());
        _validation.ValidateAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result.Ok());
        _validation.ValidatePolicyAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result.Ok());
        _files.ApplyAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Ok());
        _instances.UpdateAsync(Arg.Any<Instance>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(call.ArgAt<Instance>(0)));
        var busy = Substitute.For<IInstanceBusyManager>();
        busy.MarkBusyAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(true);

        foreach (var order in new[]
                 {
                     LifecycleOrder.CreateTransition, LifecycleOrder.OnExecute, LifecycleOrder.ChangeState,
                     LifecycleOrder.OnEntry, LifecycleOrder.Auto, LifecycleOrder.Finalize
                 })
        {
            var step = Substitute.For<ITransitionStep>();
            step.Order.Returns(order);
            step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(call => Record(call.Arg<TransitionExecutionContext>(), order));
            _steps.Add(step);
        }

        _pipeline = new TransitionPipeline(
            new TransitionExecutor(_steps, _executorLogger),
            new ContinuationDispatcher([new InlineContinuationStrategy()]),
            busy, _contextFactory, _instances, _jobs, Substitute.For<IUnitOfWorkManager>(), _validation,
            new PipelineProfileResolver(), Substitute.For<IStateNotificationScheduler>(), _admission,
            Substitute.For<IInstanceStatusLock>(), _files, clock, _logger,
            transientInputAdmission: new TransientInputAdmission(_rawBody));
    }

    // ---- intake -------------------------------------------------------------------------------

    [Fact]
    public async Task ARequest_IsAdmittedBeforeTheFirstStep()
    {
        var context = Context(Declaring, declares: true, Payload());
        var workflowContext = WorkflowContext(context);
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result<TransitionExecutionContext>.Ok(context));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        var first = _seen.First();
        first.Order.ShouldBe(LifecycleOrder.CreateTransition);
        first.Value.ShouldBe(Secret, "the hop's steps read the value from the holder");
        first.Data.ShouldNotBeNull().ShouldNotContain(Secret);
        first.Data.ShouldContain("ali");
        JsonSerializer.Serialize(context.HopInput).ShouldNotContain(Secret);
        workflowContext.Data!.Attributes!.Value.GetRawText().ShouldNotContain(Secret, Case.Sensitive, "the sync response's `input` reads this");
        workflowContext.Data.Attributes.Value.GetRawText().ShouldContain("ali");
        _rawBody.Received(1).RemoveRawBodyAttributePaths(Arg.Is<IReadOnlyList<string>>(p => p.SequenceEqual(new[] { "password" })));
    }

    [Fact]
    public async Task TheDeclaringHop_RunsEveryStepInsideTheWithholdingScope_AndDropsTheValuesWhenItEnds()
    {
        var context = Context(Declaring, declares: true, Payload());
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result<TransitionExecutionContext>.Ok(context));

        (await _pipeline.RunAsync(WorkflowContext(context), CancellationToken.None)).IsSuccess.ShouldBeTrue();

        _seen.Count.ShouldBe(_steps.Count);
        _seen.ShouldAllBe(s => s.Withholding);
        TransientInputDiagnostics.IsWithholding.ShouldBeFalse("the scope closes with the hop");
        var holder = context.TransientInput.ShouldNotBeNull();
        holder.Count.ShouldBe(0, "nothing after the hop can read the values through a kept reference");
        holder.TryGetString("password", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task ARequestWithoutTheField_StillRunsAsADeclaringHop_WithAnEmptyHolder()
    {
        var context = Context(Declaring, declares: true, JsonSerializer.SerializeToElement(new { userName = "ali" }));
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result<TransitionExecutionContext>.Ok(context));

        (await _pipeline.RunAsync(WorkflowContext(context), CancellationToken.None)).IsSuccess.ShouldBeTrue();

        _seen.ShouldAllBe(s => s.Withholding && s.Value == null);
        _seen.First().Data.ShouldBe("""{"userName":"ali"}""");
    }

    [Fact]
    public async Task ATransitionWithoutTheDeclaration_IsUntouched()
    {
        var context = Context("plain", declares: false, Payload());
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result<TransitionExecutionContext>.Ok(context));
        var workflowContext = WorkflowContext(context);

        (await _pipeline.RunAsync(workflowContext, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        context.TransientInput.ShouldBeNull();
        _seen.ShouldAllBe(s => !s.Withholding);
        _seen.First().Data.ShouldNotBeNull().ShouldContain(Secret);
        workflowContext.Data!.Attributes!.Value.GetRawText().ShouldContain(Secret);
        _rawBody.DidNotReceiveWithAnyArgs().RemoveRawBodyAttributePaths(default!);
    }

    [Fact]
    public async Task ARelayFromAnOlderParent_IsAdmittedThoughItSkipsTheSchema()
    {
        var context = Context(Declaring, declares: true, Payload());
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result<TransitionExecutionContext>.Ok(context));
        var workflowContext = WorkflowContext(context);
        workflowContext.IsPreReserved = true;
        workflowContext.ChainReservedRelay = true;

        (await _pipeline.RunAsync(workflowContext, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        await _validation.DidNotReceiveWithAnyArgs().ValidateAsync(default!, default);
        _seen.First().Value.ShouldBe(Secret);
        _seen.First().Data.ShouldNotBeNull().ShouldNotContain(Secret);
        workflowContext.Data!.Attributes!.Value.GetRawText().ShouldNotContain(Secret);
    }

    [Fact]
    public async Task ARelayCarryingANonStringValue_IsRefusedBeforeAnyStepOrReserve()
    {
        var context = Context(Declaring, declares: true, JsonSerializer.SerializeToElement(new { password = 1234 }));
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result<TransitionExecutionContext>.Ok(context));
        var workflowContext = WorkflowContext(context);
        workflowContext.IsPreReserved = true;
        workflowContext.ChainReservedRelay = true;

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.TransientInputNotString);
        result.Error.Message.ShouldNotBeNull().ShouldNotContain("1234");
        _seen.ShouldBeEmpty();
        await _admission.DidNotReceiveWithAnyArgs().ReserveAsync(default!, default);
    }

    [Fact]
    public async Task AValidatedStart_KeepsTheHolderItCarries()
    {
        // The start path admits before it persists the instance row and hands the holder over on the context
        // (PayloadSchemaValidated): the pipeline neither extracts again nor replaces the holder.
        var holder = new TransientInputValues(new Dictionary<string, string> { ["password"] = Secret });
        var context = Context(Declaring, declares: true, JsonSerializer.SerializeToElement(new { userName = "ali" }));
        context.TransientInput = holder;
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result<TransitionExecutionContext>.Ok(context));
        var workflowContext = WorkflowContext(context);
        workflowContext.PayloadSchemaValidated = true;

        (await _pipeline.RunAsync(workflowContext, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        context.TransientInput.ShouldBeSameAs(holder);
        _seen.ShouldAllBe(s => s.Withholding && s.Value == Secret);
        holder.Count.ShouldBe(0);
        _rawBody.DidNotReceiveWithAnyArgs().RemoveRawBodyAttributePaths(default!);
    }

    [Fact]
    public async Task AnAdmissionThatRunsTwice_IsIdempotent()
    {
        // Validation (the sync path's intake) admits first; the pipeline's own admission must then be a no-op.
        var context = Context(Declaring, declares: true, Payload());
        _validation.ValidateAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call => new TransientInputAdmission(_rawBody).Admit(call.Arg<TransitionExecutionContext>()));
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result<TransitionExecutionContext>.Ok(context));

        (await _pipeline.RunAsync(WorkflowContext(context), CancellationToken.None)).IsSuccess.ShouldBeTrue();

        _seen.First().Value.ShouldBe(Secret);
        _rawBody.ReceivedWithAnyArgs(1).RemoveRawBodyAttributePaths(default!);
    }

    [Fact]
    public async Task ARefusalAfterAdmission_DropsTheValues_AndRunsNoStep()
    {
        // The intake admitted the values, then the state-machine policy refused: no hop opens, so the refusal drops them.
        var context = Context(Declaring, declares: true, Payload());
        _validation.ValidateAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                new TransientInputAdmission(_rawBody).Admit(call.Arg<TransitionExecutionContext>());
                return Result.Fail(Error.Validation("Transition:Policy", "not available in this state"));
            });
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result<TransitionExecutionContext>.Ok(context));

        (await _pipeline.RunAsync(WorkflowContext(context), CancellationToken.None)).IsSuccess.ShouldBeFalse();

        _seen.ShouldBeEmpty();
        context.TransientInput.ShouldNotBeNull().Count.ShouldBe(0);
    }

    [Fact]
    public async Task AFileAdmissionRefusal_DropsTheValues()
    {
        // The x-storage swap runs right after the transient admission: its refusal is the first one with values admitted.
        var context = Context(Declaring, declares: true, Payload());
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result<TransitionExecutionContext>.Ok(context));
        _files.ApplyAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(Error.Failure("Instance:100047", "file store unavailable")));

        (await _pipeline.RunAsync(WorkflowContext(context), CancellationToken.None)).IsSuccess.ShouldBeFalse();

        _seen.ShouldBeEmpty();
        context.TransientInput.ShouldNotBeNull().Count.ShouldBe(0);
    }

    [Fact]
    public async Task AContextThatCannotBeBuilt_DropsTheValuesTheStartHandedIn()
    {
        var values = new TransientInputValues(new Dictionary<string, string> { ["password"] = Secret });
        var context = Context(Declaring, declares: true, Payload());
        var workflowContext = WorkflowContext(context);
        workflowContext.TransientInput = values;
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionExecutionContext>.Fail(Error.NotFound("Instance:100013", "gone")));

        (await _pipeline.RunAsync(workflowContext, CancellationToken.None)).IsSuccess.ShouldBeFalse();

        values.Count.ShouldBe(0);
    }

    [Fact]
    public async Task AReserveRefusal_DropsTheValues()
    {
        var context = Context(Declaring, declares: true, Payload());
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result<TransitionExecutionContext>.Ok(context));
        _admission.ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(Error.Conflict("Instance:Busy", "busy")));

        (await _pipeline.RunAsync(WorkflowContext(context), CancellationToken.None)).IsSuccess.ShouldBeFalse();

        _seen.ShouldBeEmpty();
        context.TransientInput.ShouldNotBeNull().Count.ShouldBe(0);
    }

    // ---- chain --------------------------------------------------------------------------------

    [Fact]
    public async Task AChainedAutomaticHop_NeitherSeesTheValuesNorWithholds()
    {
        var first = Context(Declaring, declares: true, Payload());
        var chained = Context("auto-next", declares: false, null);
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result<TransitionExecutionContext>.Ok(first));
        _contextFactory.CreateFromPreloaded(Arg.Any<WorkflowExecutionContext>(), Arg.Any<Definitions.Workflow>(), Arg.Any<Instance>())
            .Returns(Result<TransitionExecutionContext>.Ok(chained));
        var auto = _steps.Single(s => s.Order == LifecycleOrder.Auto);
        auto.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var ctx = call.Arg<TransitionExecutionContext>();
                Record(ctx, LifecycleOrder.Auto);
                if (ctx.TransitionKey != Declaring)
                    return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
                ctx.Directives.RequestNextTransition(new NextTransitionRequest("auto-next", "auto"));
                return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.SkipTo(LifecycleOrder.Finalize)));
            });

        (await _pipeline.RunAsync(WorkflowContext(first), CancellationToken.None)).IsSuccess.ShouldBeTrue();

        _seen.Where(s => s.TransitionKey == Declaring).ShouldAllBe(s => s.Withholding);
        var chainedHop = _seen.Where(s => s.TransitionKey == "auto-next").ToList();
        chainedHop.ShouldNotBeEmpty();
        chainedHop.ShouldAllBe(s => !s.Withholding && s.Value == null);
        chained.TransientInput.ShouldBeNull();
        first.TransientInput!.Count.ShouldBe(0, "the values are dropped when the declaring hop hands over");
    }

    // ---- failure ------------------------------------------------------------------------------

    [Fact]
    public async Task AStepThatThrows_InTheDeclaringHop_FaultsWithAWithheldIncident()
    {
        var context = Context(Declaring, declares: true, Payload());
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result<TransitionExecutionContext>.Ok(context));
        var thrown = new FormatException($"The input string '{Secret}' was not in a correct format.");
        _steps[1].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<StepOutcome>>>(_ => throw thrown);
        _executorLogger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);

        await _pipeline.RunAsync(WorkflowContext(context), CancellationToken.None);

        var stepLog = _executorLogger.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(ILogger.Log) && (LogLevel)c.GetArguments()[0]! == LogLevel.Error);
        var loggedException = stepLog.GetArguments()[3].ShouldBeOfType<WithheldDiagnosticsException>();
        loggedException.OriginalTypeName.ShouldBe(typeof(FormatException).FullName);
        loggedException.ToString().ShouldNotContain(Secret);
        var incident = context.Instance.GetLoadedIncidents().ShouldHaveSingleItem();
        incident.ErrorCode.ShouldBe(nameof(FormatException));
        (incident.Message ?? string.Empty).ShouldNotContain(Secret);
        var trace = incident.StackTrace.ShouldNotBeNull();
        trace.ShouldNotContain(Secret);
        trace.ShouldContain(typeof(FormatException).FullName!);
        trace.ShouldContain("at ", Case.Sensitive, "the frames stay");
        TransientInputDiagnostics.IsWithholding.ShouldBeFalse();
    }

    [Fact]
    public async Task AFailureCause_InTheDeclaringHop_IsLoggedAndKeptWithheld()
    {
        var context = Context(Declaring, declares: true, Payload());
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result<TransitionExecutionContext>.Ok(context));
        _logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var cause = new ArgumentException($"no customer for {Secret}");
        _steps[1].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<TransitionExecutionContext>().FailureCause = cause;
                return Task.FromResult(Result<StepOutcome>.Fail(Error.Failure("Execution:200002", $"mapping failed: {Secret}")));
            });

        await _pipeline.RunAsync(WorkflowContext(context), CancellationToken.None);

        var faultLog = _logger.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ILogger.Log))
            .Single(c => ((EventId)c.GetArguments()[1]!).Id == 10130);
        faultLog.GetArguments()[2]!.ToString()!.ShouldNotContain(Secret);
        var logged = faultLog.GetArguments()[3].ShouldBeOfType<WithheldDiagnosticsException>();
        logged.ToString().ShouldNotContain(Secret);
        logged.OriginalTypeName.ShouldBe(typeof(ArgumentException).FullName);
        var incident = context.Instance.GetLoadedIncidents().ShouldHaveSingleItem();
        incident.ErrorCode.ShouldBe("Execution:200002");
        (incident.Message ?? string.Empty).ShouldNotContain(Secret);
        (incident.StackTrace ?? string.Empty).ShouldNotContain(Secret);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task TheExecutorsErrorForAThrowingStep_IsWithheld_InsideTheHop(bool insideTheHop, bool throwOutsideTheStep)
    {
        // The error leaves the hop: a client-facing or untouched failure is returned to the caller and its span status is set
        // after the scope closed, so the text has to be withheld where the executor builds it.
        var context = Context(Declaring, declares: true, Payload());
        var thrown = new FormatException($"The input string '{Secret}' was not in a correct format.");
        var step = Substitute.For<ITransitionStep>();
        step.Order.Returns(LifecycleOrder.OnExecute);
        if (throwOutsideTheStep)
            step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.With(_ => throw thrown))));
        else
            step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns<Task<Result<StepOutcome>>>(_ => throw thrown);
        var executor = new TransitionExecutor([step], Substitute.For<ILogger<TransitionExecutor>>());

        Result result;
        using (TransientInputDiagnostics.BeginIf(insideTheHop))
            result = await executor.ExecuteOneAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        context.FailureCause.ShouldBeSameAs(thrown, "the cause stays the real exception; its sinks withhold it");
        if (insideTheHop)
            result.Error.Message.ShouldBe(TransientInputDiagnostics.WithheldText);
        else
            result.Error.Message.ShouldNotBeNull().ShouldContain(Secret);
    }

    [Fact]
    public async Task AFailureOutsideADeclaringHop_KeepsItsText()
    {
        var context = Context("plain", declares: false, Payload());
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result<TransitionExecutionContext>.Ok(context));
        var thrown = new FormatException($"bad {Secret}");
        _steps[1].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<StepOutcome>>>(_ => throw thrown);

        await _pipeline.RunAsync(WorkflowContext(context), CancellationToken.None);

        context.Instance.GetLoadedIncidents().ShouldHaveSingleItem().StackTrace.ShouldBe(thrown.ToString());
    }

    // ---- helpers ------------------------------------------------------------------------------

    private static JsonElement Payload() => JsonSerializer.SerializeToElement(new { userName = "ali", password = Secret });

    private Task<Result<StepOutcome>> Record(TransitionExecutionContext context, int order)
    {
        var value = context.TransientInput is { } holder && holder.TryGetString("password", out var v) ? v : null;
        _seen.Add((context.TransitionKey, order, TransientInputDiagnostics.IsWithholding, value,
            context.DataElement?.GetRawText()));
        return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
    }

    private static WorkflowExecutionContext WorkflowContext(TransitionExecutionContext context) => new()
    {
        Domain = context.Domain,
        InstanceId = context.InstanceId.ToString(),
        WorkflowKey = context.WorkflowKey,
        WorkflowVersion = context.Workflow.Version,
        TransitionKey = context.TransitionKey,
        TriggerType = TriggerType.Manual,
        Mode = ExecMode.Sync,
        Actor = ExecutionActor.User,
        CorrelationId = context.CorrelationId,
        RequestedAt = DateTimeOffset.UtcNow,
        Data = context.DataElement is { } data ? new TransitionDataInfo(data.Clone()) : null
    };

    private static TransitionExecutionContext Context(string key, bool declares, JsonElement? data)
    {
        var workflow = Workflow();
        var transition = Transition.Create(key, null, "state1", TriggerType.Manual, "Patch");
        if (declares)
            transition.SetTransientInput(["password"]);
        var instance = Instance.Create(Guid.NewGuid(), "transient-flow", "1.0.0");

        return new TransitionExecutionContext
        {
            InstanceId = instance.Id,
            Domain = "test-domain",
            WorkflowKey = "transient-flow",
            TransitionKey = key,
            Trigger = TriggerType.Manual,
            Actor = ExecutionActor.User,
            CorrelationId = Guid.NewGuid().ToString("N"),
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Workflow = workflow,
            Current = workflow.GetState("state1").Value!,
            Transition = transition,
            Instance = instance,
            Data = data,
            Headers = new Dictionary<string, string?>(),
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16]
        };
    }

    private static Definitions.Workflow Workflow()
    {
        const string json = """
        {
            "type": "F", "timeout": null, "labels": [], "functions": [], "features": [],
            "states": [ { "key": "state1", "type": "P", "transitions": [] } ],
            "sharedTransitions": [], "extensions": [],
            "startTransition": {"key": "start", "from": null, "target": "state1", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null}
        }
        """;
        var workflow = JsonSerializer.Deserialize<Definitions.Workflow>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        })!;
        workflow.SetReference(new Reference("transient-flow", "test-domain", "sys-flows", "1.0.0"));
        return workflow;
    }
}
